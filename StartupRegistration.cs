using Microsoft.Win32;

internal sealed class StartupRegistration(RegistryKey userRegistry, string executablePath)
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "WifiTrackpad";
    private const int MaxCommandLength = 260;
    private readonly string command = $"\"{executablePath}\"";

    public bool IsEnabled()
    {
        using var key = userRegistry.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) is string saved &&
            string.Equals(saved, command, StringComparison.OrdinalIgnoreCase);
    }

    public void SetEnabled(bool enabled)
    {
        if (!enabled)
        {
            using var existing = userRegistry.OpenSubKey(RunKey, writable: true);
            existing?.DeleteValue(ValueName, throwOnMissingValue: false);
            return;
        }

        if (command.Length > MaxCommandLength)
            throw new InvalidOperationException("触摸板安装路径太长，Windows 无法在登录时启动它。");

        using var key = userRegistry.CreateSubKey(RunKey);
        key.SetValue(ValueName, command, RegistryValueKind.String);
    }
}
