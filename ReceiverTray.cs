using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using Microsoft.Win32;

internal sealed record ReceiverAddress(Uri Url, string Adapter)
{
    public override string ToString() => string.IsNullOrEmpty(Adapter) ? Url.AbsoluteUri : $"{Adapter} · {Url.AbsoluteUri}";
}

internal static class ReceiverTray
{
    private const string Title = "Wi-Fi 触摸板";

    public static void ShowMessage(string message, MessageBoxIcon icon = MessageBoxIcon.Information) =>
        MessageBox.Show(message, Title, MessageBoxButtons.OK, icon);

    public static Task RunAsync(IReadOnlyList<ReceiverAddress> addresses, string pairingCode,
        string dataDirectory, Func<string> bluetoothStatus, IHostApplicationLifetime lifetime)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                Application.EnableVisualStyles();
                using var context = new ApplicationContext();
                using var dispatcher = new Control();
                _ = dispatcher.Handle;
                using var stopping = lifetime.ApplicationStopping.Register(() => dispatcher.BeginInvoke(context.ExitThread));
                using var menu = new ContextMenuStrip();
                using var details = new ConnectionForm(addresses, pairingCode, bluetoothStatus);
                void ShowDetails()
                {
                    if (!details.Visible)
                        details.Show();
                    if (details.WindowState == FormWindowState.Minimized)
                        details.WindowState = FormWindowState.Normal;
                    details.Activate();
                }

                menu.Items.Add("连接信息", null, (_, _) => ShowDetails());
                menu.Items.Add("打开证书目录", null, (_, _) => OpenFolder(dataDirectory));
                AddStartupOption(menu);
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add("退出", null, (_, _) => lifetime.StopApplication());
                using var notify = new NotifyIcon
                {
                    Text = Title,
                    Icon = SystemIcons.Application,
                    ContextMenuStrip = menu,
                    Visible = true
                };
                notify.DoubleClick += (_, _) => ShowDetails();
                Application.Run(context);
                completion.SetResult();
            }
            catch (Exception error)
            {
                completion.SetException(error);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static void AddStartupOption(ContextMenuStrip menu)
    {
        var startup = new StartupRegistration(Registry.CurrentUser, Path.Combine(AppContext.BaseDirectory, "WifiTrackpad.exe"));
        var option = new ToolStripMenuItem("开机自启");
        menu.Opening += (_, _) =>
        {
            try
            {
                option.Checked = startup.IsEnabled();
                option.ToolTipText = "";
                option.Enabled = true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                option.Enabled = false;
                option.ToolTipText = "无法读取当前用户的启动项。";
            }
        };
        option.Click += (_, _) =>
        {
            try
            {
                var enable = !startup.IsEnabled();
                startup.SetEnabled(enable);
                option.Checked = enable;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                System.Security.SecurityException or InvalidOperationException)
            {
                ShowMessage($"无法更改开机自启：{error.Message}", MessageBoxIcon.Warning);
            }
        };
        menu.Items.Add(option);
    }

    private static void OpenFolder(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception error) { ShowMessage(error.Message, MessageBoxIcon.Warning); }
    }

    private sealed class ConnectionForm : Form
    {
        private readonly System.Windows.Forms.Timer statusTimer = new() { Interval = 1000 };

        public ConnectionForm(IReadOnlyList<ReceiverAddress> addresses, string pairingCode, Func<string> bluetoothStatus)
        {
            Text = Title;
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.Font;
            ClientSize = new Size(560, 220);
            MinimumSize = new Size(450, 260);
            ShowInTaskbar = true;

            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(18),
                ColumnCount = 1,
                AutoScroll = true
            };
            Controls.Add(layout);

            layout.Controls.Add(new Label { Text = "手机连接地址", AutoSize = true });
            var endpoints = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList };
            endpoints.Items.AddRange(addresses.Cast<object>().ToArray());
            if (endpoints.Items.Count > 0)
                endpoints.SelectedIndex = 0;
            layout.Controls.Add(endpoints);
            var copies = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top };
            copies.Controls.Add(CopyButton("复制 Wi-Fi 地址", () => (endpoints.SelectedItem as ReceiverAddress)?.Url.AbsoluteUri));
            copies.Controls.Add(CopyButton("复制蓝牙入口", () => endpoints.SelectedItem is ReceiverAddress address
                ? new Uri(address.Url, "/ble").AbsoluteUri : null));
            layout.Controls.Add(copies);

            var pairing = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top };
            pairing.Controls.Add(new Label { Text = $"临时配对码  {pairingCode}", AutoSize = true, Margin = new Padding(3, 10, 8, 3) });
            pairing.Controls.Add(CopyButton("复制配对码", () => pairingCode));
            layout.Controls.Add(pairing);
            var status = new Label { AutoSize = true };
            layout.Controls.Add(status);
            statusTimer.Tick += (_, _) => status.Text = bluetoothStatus();
            VisibleChanged += (_, _) =>
            {
                if (Disposing || IsDisposed)
                    return;
                statusTimer.Enabled = Visible;
                if (Visible)
                    status.Text = bluetoothStatus();
            };
            FormClosing += (_, args) =>
            {
                if (args.CloseReason == CloseReason.UserClosing)
                {
                    args.Cancel = true;
                    Hide();
                }
            };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                statusTimer.Dispose();
            base.Dispose(disposing);
        }

        private static Button CopyButton(string label, Func<string?> getValue)
        {
            var button = new Button { Text = label, AutoSize = true };
            button.Click += (_, _) =>
            {
                if (getValue() is not { Length: > 0 } value)
                    return;
                try { Clipboard.SetText(value); }
                catch (System.Runtime.InteropServices.ExternalException)
                {
                    ShowMessage("剪贴板正被占用，请稍后再试。", MessageBoxIcon.Warning);
                }
            };
            return button;
        }
    }
}
