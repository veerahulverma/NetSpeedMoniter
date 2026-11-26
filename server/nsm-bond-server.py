#!/usr/bin/env python3
"""
NetSpeed Monitor - bonding server
=================================
Runs on your own (free) cloud server. NetSpeed Monitor on your PC connects to it over ALL of your
internet connections at once and splits every download/upload into pieces across them. This server
puts the pieces back together and talks to websites from ONE IP address (the server's), so you get
the combined speed of all your connections AND a single IP.

Needs only Python 3.7+ (already included in Ubuntu). No other software.

  Run once (foreground):   python3 nsm-bond-server.py --password YOUR_PASSWORD
  Install as a service:    sudo python3 nsm-bond-server.py --install --password YOUR_PASSWORD
  Remove the service:      sudo python3 nsm-bond-server.py --uninstall

Options: --port 8443 (default)

Open source, MIT License - Copyright (c) 2026 Rahul Verma
"""
import argparse
import asyncio
import hashlib
import hmac
import ipaddress
import os
import secrets
import socket
import struct
import subprocess
import sys
import time

VERSION = "1.0"
MAGIC = b"NSMB1"
HDR = struct.Struct("!BIII")          # type, stream id, sequence, payload length
T_OPEN, T_OPEN_OK, T_OPEN_FAIL, T_DATA, T_FIN, T_RST, T_PING = 1, 2, 3, 4, 5, 6, 7
CHUNK = 16384                          # payload size per piece
HIGH_WATER = 256 * 1024                # per-link send backlog before we wait
MAX_REORDER = 32 * 1024 * 1024         # per-stream reorder buffer limit (bytes)

BLOCKED_NETS = [ipaddress.ip_network(n) for n in (
    "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12",
    "192.168.0.0/16", "224.0.0.0/4", "240.0.0.0/4", "::1/128", "fc00::/7", "fe80::/10")]


def log(*a):
    print(time.strftime("%Y-%m-%d %H:%M:%S"), *a, flush=True)


ALLOW_PRIVATE = False   # --allow-private, for local testing only


def is_public(ip):
    if ALLOW_PRIVATE:
        return True
    try:
        addr = ipaddress.ip_address(ip)
    except ValueError:
        return False
    return not any(addr in n for n in BLOCKED_NETS)


class Stream:
    """One website connection (browser <-> website), carried as pieces over all links."""

    def __init__(self, session, sid):
        self.session, self.sid = session, sid
        self.writer = None              # connection to the website
        self.out_seq = 0                # pieces sent to the PC
        self.in_next = 0                # next piece expected from the PC
        self.in_buf = {}                # out-of-order pieces from the PC
        self.in_bytes = 0
        self.fin_at = None              # PC finished sending after this many pieces
        self.closed = False

    async def open(self, target):
        host, _, port = target.rpartition(":")
        host = host.strip("[]")
        try:
            port = int(port)
            infos = await asyncio.get_event_loop().getaddrinfo(host, port, type=socket.SOCK_STREAM)
            ips = [i[4][0] for i in infos if is_public(i[4][0])]
            if not ips:
                raise OSError("address not allowed")
            reader, self.writer = await asyncio.wait_for(asyncio.open_connection(ips[0], port), 15)
        except Exception as e:
            await self.session.send(T_OPEN_FAIL, self.sid, 0, str(e)[:200].encode())
            self.session.streams.pop(self.sid, None)
            return
        await self.session.send(T_OPEN_OK, self.sid, 0, b"")
        asyncio.ensure_future(self.from_site(reader))

    async def from_site(self, reader):
        try:
            while True:
                data = await reader.read(CHUNK)
                if not data:
                    break
                await self.session.send(T_DATA, self.sid, self.out_seq, data)
                self.out_seq += 1
            await self.session.send(T_FIN, self.sid, self.out_seq, b"")
        except Exception:
            await self.session.send(T_RST, self.sid, 0, b"")
            self.close()

    def on_data(self, seq, payload):
        if self.closed or self.writer is None:
            return
        if seq < self.in_next:
            return
        self.in_buf[seq] = payload
        self.in_bytes += len(payload)
        if self.in_bytes > MAX_REORDER:
            self.close()
            return
        while self.in_next in self.in_buf:
            p = self.in_buf.pop(self.in_next)
            self.in_bytes -= len(p)
            self.writer.write(p)
            self.in_next += 1
        self.maybe_finish()

    def on_fin(self, seq):
        self.fin_at = seq
        self.maybe_finish()

    def maybe_finish(self):
        if self.fin_at is not None and self.in_next >= self.fin_at and self.writer is not None:
            try:
                self.writer.write_eof()
            except Exception:
                pass

    def close(self):
        if self.closed:
            return
        self.closed = True
        self.session.streams.pop(self.sid, None)
        if self.writer is not None:
            try:
                self.writer.close()
            except Exception:
                pass


class Session:
    """All links (one per internet connection) from one PC."""

    def __init__(self, sid):
        self.id = sid
        self.links = []                 # StreamWriters to the PC, one per network
        self.streams = {}
        self.rr = 0

    async def send(self, ftype, sid, seq, payload):
        frame = HDR.pack(ftype, sid, seq, len(payload)) + payload
        while True:
            alive = [w for w in self.links if not w.is_closing()]
            if not alive:
                raise ConnectionError("no links")
            # least backlog first; round-robin between equals
            self.rr += 1
            best = min(alive, key=lambda w: (w.transport.get_write_buffer_size(), (id(w) + self.rr) % 7))
            best.write(frame)
            if best.transport.get_write_buffer_size() > HIGH_WATER:
                try:
                    await best.drain()
                except Exception:
                    continue
            return

    def link_lost(self, w):
        if w in self.links:
            self.links.remove(w)
        # Pieces that were on the lost link are gone: reset open connections (the browser retries them).
        for st in list(self.streams.values()):
            st.close()
            asyncio.ensure_future(self.safe_send(T_RST, st.sid))

    async def safe_send(self, t, sid):
        try:
            await self.send(t, sid, 0, b"")
        except Exception:
            pass


SESSIONS = {}


async def handle_link(reader, writer, password):
    peer = writer.get_extra_info("peername")
    sock = writer.get_extra_info("socket")
    try:
        sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        sock.setsockopt(socket.SOL_SOCKET, socket.SO_SNDBUF, 512 * 1024)
    except Exception:
        pass
    writer.transport.set_write_buffer_limits(high=HIGH_WATER)
    session = None
    try:
        nonce = secrets.token_bytes(16)
        writer.write(MAGIC + nonce)
        await writer.drain()
        hello = await asyncio.wait_for(reader.readexactly(1 + 16 + 32), 15)
        mode, sess_id, mac = hello[0], hello[1:17], hello[17:]
        expect = hmac.new(password.encode(), nonce + hello[:17], hashlib.sha256).digest()
        if not hmac.compare_digest(mac, expect):
            writer.write(b"\x01" + bytes(16))
            await writer.drain()
            log("rejected (wrong password) from", peer)
            return
        if mode == 1:
            sess_id = secrets.token_bytes(16)
            session = SESSIONS[sess_id] = Session(sess_id)
        else:
            session = SESSIONS.get(sess_id)
            if session is None:
                writer.write(b"\x02" + bytes(16))
                await writer.drain()
                return
        writer.write(b"\x00" + sess_id)
        await writer.drain()
        session.links.append(writer)
        log("link", len(session.links), "joined session", sess_id.hex()[:8], "from", peer)

        while True:
            h = await reader.readexactly(HDR.size)
            ftype, sid, seq, length = HDR.unpack(h)
            payload = await reader.readexactly(length) if length else b""
            if ftype == T_DATA:
                st = session.streams.get(sid)
                if st:
                    st.on_data(seq, payload)
            elif ftype == T_OPEN:
                st = Stream(session, sid)
                session.streams[sid] = st
                asyncio.ensure_future(st.open(payload.decode("utf-8", "replace")))
            elif ftype == T_FIN:
                st = session.streams.get(sid)
                if st:
                    st.on_fin(seq)
            elif ftype == T_RST:
                st = session.streams.get(sid)
                if st:
                    st.close()
            elif ftype == T_PING:
                pass
    except (asyncio.IncompleteReadError, ConnectionError, asyncio.TimeoutError, OSError):
        pass
    finally:
        if session is not None:
            session.link_lost(writer)
            if not session.links:
                SESSIONS.pop(session.id, None)
                log("session", session.id.hex()[:8], "ended")
        try:
            writer.close()
        except Exception:
            pass


async def main(port, password):
    server = await asyncio.start_server(lambda r, w: handle_link(r, w, password), host=None, port=port,
                                        reuse_address=True, backlog=256)
    log("NetSpeed Monitor bonding server", VERSION, "listening on port", port)
    async with server:
        await server.serve_forever()


SERVICE = "/etc/systemd/system/nsm-bond.service"


def install(port, password):
    if os.geteuid() != 0:
        sys.exit("Please run the install with sudo.")
    dest = "/opt/nsm-bond/nsm-bond-server.py"
    os.makedirs("/opt/nsm-bond", exist_ok=True)
    with open(os.path.abspath(__file__), "rb") as f, open(dest, "wb") as o:
        o.write(f.read())
    with open("/opt/nsm-bond/password", "w") as f:
        f.write(password)
    os.chmod("/opt/nsm-bond/password", 0o600)
    with open(SERVICE, "w") as f:
        f.write("[Unit]\nDescription=NetSpeed Monitor bonding server\nAfter=network-online.target\n\n"
                "[Service]\nExecStart=/usr/bin/python3 %s --port %d --password-file /opt/nsm-bond/password\n"
                "Restart=always\nRestartSec=3\nLimitNOFILE=65535\n\n[Install]\nWantedBy=multi-user.target\n" % (dest, port))
    # Oracle's Ubuntu images block incoming ports with iptables: open ours (and keep it after reboots).
    subprocess.call(["iptables", "-I", "INPUT", "-p", "tcp", "--dport", str(port), "-j", "ACCEPT"])
    if os.path.exists("/usr/sbin/netfilter-persistent"):
        subprocess.call(["netfilter-persistent", "save"])
    subprocess.call(["sysctl", "-w", "net.core.rmem_max=16777216", "net.core.wmem_max=16777216"])
    subprocess.call(["systemctl", "daemon-reload"])
    subprocess.call(["systemctl", "enable", "--now", "nsm-bond"])
    print("\nInstalled. The bonding server is running on port %d and starts automatically." % port)
    print("Remember to also allow TCP port %d in your cloud provider's firewall (Oracle: VCN > Security List)." % port)


def uninstall():
    subprocess.call(["systemctl", "disable", "--now", "nsm-bond"])
    for p in (SERVICE, "/opt/nsm-bond/nsm-bond-server.py", "/opt/nsm-bond/password"):
        try:
            os.remove(p)
        except OSError:
            pass
    subprocess.call(["systemctl", "daemon-reload"])
    print("Removed.")


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description="NetSpeed Monitor bonding server")
    ap.add_argument("--port", type=int, default=8443)
    ap.add_argument("--password")
    ap.add_argument("--password-file")
    ap.add_argument("--install", action="store_true")
    ap.add_argument("--uninstall", action="store_true")
    ap.add_argument("--allow-private", action="store_true", help=argparse.SUPPRESS)
    a = ap.parse_args()
    ALLOW_PRIVATE = a.allow_private
    if a.uninstall:
        uninstall()
        sys.exit(0)
    pw = a.password
    if a.password_file:
        with open(a.password_file) as f:
            pw = f.read().strip()
    if not pw or len(pw) < 8:
        sys.exit("Please give a password of at least 8 characters: --password YOUR_PASSWORD")
    if a.install:
        install(a.port, pw)
        sys.exit(0)
    try:
        asyncio.run(main(a.port, pw))
    except KeyboardInterrupt:
        pass
