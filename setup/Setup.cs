using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("NetSpeed Monitor Setup")]
[assembly: AssemblyProduct("NetSpeed Monitor")]
[assembly: AssemblyDescription("Installer for NetSpeed Monitor")]
[assembly: AssemblyCopyright("Copyright (c) 2026 Rahul Verma - MIT License")]
[assembly: AssemblyVersion("1.5.0.0")]
[assembly: AssemblyFileVersion("1.5.0.0")]

namespace NetSpeedSetup
{
    class SetupForm : Form
    {
        const string AppName = "NetSpeed Monitor";
        const string ExeName = "NetSpeedMonitor.exe";
        readonly TextBox txtPath;
        readonly CheckBox chkAuto, chkDesk, chkLaunch;
        readonly Button btnInstall, btnCancel, btnBrowse;
        readonly Label lblStatus;

        public SetupForm()
        {
            SuspendLayout();
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Segoe UI", 9F);
            Text = AppName + " Setup";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(520, 318);
            BackColor = Color.White;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            var header = new Panel { BackColor = Color.FromArgb(37, 99, 235) };
            header.SetBounds(0, 0, 520, 78);
            Controls.Add(header);
            var title = new Label { Text = AppName, ForeColor = Color.White, Font = new Font("Segoe UI Semibold", 16F), AutoSize = false };
            title.SetBounds(20, 8, 480, 36);
            header.Controls.Add(title);
            var sub = new Label { Text = "Live upload / download speed on your taskbar, with automatic internet switching.", ForeColor = Color.FromArgb(219, 234, 254), AutoSize = false };
            sub.SetBounds(22, 46, 490, 20);
            header.Controls.Add(sub);

            var lbl = new Label { Text = "Install folder:", AutoSize = false };
            lbl.SetBounds(20, 94, 200, 20);
            Controls.Add(lbl);
            txtPath = new TextBox { Text = DefaultPath() };
            txtPath.SetBounds(20, 116, 392, 24);
            Controls.Add(txtPath);
            btnBrowse = new Button { Text = "Browse..." };
            btnBrowse.SetBounds(418, 114, 82, 28);
            Controls.Add(btnBrowse);

            chkAuto = new CheckBox { Text = "Start automatically when I sign in to Windows", Checked = true };
            chkAuto.SetBounds(20, 154, 480, 22);
            Controls.Add(chkAuto);
            chkDesk = new CheckBox { Text = "Create a desktop shortcut", Checked = true };
            chkDesk.SetBounds(20, 180, 480, 22);
            Controls.Add(chkDesk);
            chkLaunch = new CheckBox { Text = "Launch " + AppName + " when setup finishes", Checked = true };
            chkLaunch.SetBounds(20, 206, 480, 22);
            Controls.Add(chkLaunch);

            lblStatus = new Label { ForeColor = Color.FromArgb(100, 110, 125), AutoSize = false };
            lblStatus.SetBounds(20, 240, 480, 20);
            Controls.Add(lblStatus);

            btnInstall = new Button { Text = "Install" };
            btnInstall.SetBounds(300, 272, 100, 32);
            Controls.Add(btnInstall);
            btnCancel = new Button { Text = "Cancel" };
            btnCancel.SetBounds(408, 272, 92, 32);
            Controls.Add(btnCancel);
            AcceptButton = btnInstall;
            CancelButton = btnCancel;
            ResumeLayout(false);
            PerformLayout();

            btnCancel.Click += (s, e) => Close();
            btnBrowse.Click += (s, e) =>
            {
                using (var d = new FolderBrowserDialog { Description = "Choose where to install " + AppName })
                    if (d.ShowDialog(this) == DialogResult.OK)
                        txtPath.Text = Path.Combine(d.SelectedPath, AppName);
            };
            btnInstall.Click += (s, e) => DoInstall();
        }

        static string DefaultPath()
        {
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\NetSpeedMonitor"))
                {
                    string p = k == null ? null : k.GetValue("InstallLocation") as string;
                    if (!string.IsNullOrEmpty(p)) return p;
                }
            }
            catch { }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), AppName);
        }

        void Status(string s) { lblStatus.Text = s; lblStatus.Refresh(); }

        void DoInstall()
        {
            string dir = txtPath.Text.Trim();
            if (dir.Length < 4 || !Path.IsPathRooted(dir))
            {
                MessageBox.Show(this, "Please choose a valid install folder.", Text);
                return;
            }
            btnInstall.Enabled = btnCancel.Enabled = btnBrowse.Enabled = false;
            UseWaitCursor = true;
            try
            {
                Status("Closing " + AppName + " if it is running...");
                foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ExeName)))
                {
                    try { p.Kill(); p.WaitForExit(4000); } catch { }
                }

                Status("Copying files...");
                Directory.CreateDirectory(dir);
                string exe = Path.Combine(dir, ExeName);
                Exception last = null;
                for (int i = 0; i < 10; i++)
                {
                    try
                    {
                        using (Stream rs = Assembly.GetExecutingAssembly().GetManifestResourceStream(ExeName))
                        using (var fs = File.Create(exe))
                            rs.CopyTo(fs);
                        last = null;
                        break;
                    }
                    catch (Exception ex) { last = ex; Thread.Sleep(500); }
                }
                if (last != null) throw last;

                Status("Registering shortcuts and startup task...");
                string args = "/install" + (chkAuto.Checked ? " autostart" : "") + (chkDesk.Checked ? " desktop" : "");
                using (var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false }))
                {
                    if (!p.WaitForExit(60000) || p.ExitCode != 0)
                        throw new Exception("The program could not finish registering itself (code " + (p.HasExited ? p.ExitCode : -1) + ").");
                }

                Status("Done.");
                if (chkLaunch.Checked) Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = dir });
                MessageBox.Show(this,
                    AppName + " was installed.\n\nThe live speed appears on your taskbar. Right-click it (or the tray icon) for options; drag it to move it.",
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                Close();
            }
            catch (Exception ex)
            {
                UseWaitCursor = false;
                Status("Installation failed.");
                MessageBox.Show(this, "Installation failed:\n\n" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                btnInstall.Enabled = btnCancel.Enabled = btnBrowse.Enabled = true;
            }
        }
    }

    static class Program
    {
        [STAThread]
        static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new SetupForm());
        }
    }
}
