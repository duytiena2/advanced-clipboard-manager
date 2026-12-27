using System;
using System.Diagnostics;
using System.IO;
using System.Security;

namespace ClipboardManager.Mac.Platform;

internal static class MacStartupRegistration
{
    private const string PlistFileName = "com.duytiena2.clipboardmanager.plist";

    private static string PlistPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Library", "LaunchAgents", PlistFileName);

    public static bool IsEnabled()
    {
        if (!OperatingSystem.IsMacOS()) return false;
        return File.Exists(PlistPath);
    }

    public static bool SetEnabled(bool enabled)
    {
        if (!OperatingSystem.IsMacOS()) return false;

        try
        {
            var path = PlistPath;
            if (!enabled)
            {
                if (File.Exists(path))
                {
                    RunLaunchCtl("unload", path);
                    File.Delete(path);
                }
                return true;
            }

            var dir = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(dir);

            string exePath = Environment.ProcessPath ?? "";
            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
            {
                exePath = "/Applications/Advanced Clipboard Manager.app/Contents/MacOS/ClipboardManager";
            }

            string escapedExe = SecurityElement.Escape(exePath) ?? exePath;
            string plistContent = $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
                <plist version="1.0">
                <dict>
                    <key>Label</key>
                    <string>com.duytiena2.clipboardmanager</string>
                    <key>ProgramArguments</key>
                    <array>
                        <string>{escapedExe}</string>
                    </array>
                    <key>RunAtLoad</key>
                    <true/>
                    <key>ProcessType</key>
                    <string>Interactive</string>
                </dict>
                </plist>
                """;

            File.WriteAllText(path, plistContent);
            RunLaunchCtl("load", path);
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MacStartupRegistration] {ex.Message}");
            return false;
        }
    }

    private static void RunLaunchCtl(string subcommand, string plistPath)
    {
        try
        {
            var psi = new ProcessStartInfo("launchctl") { UseShellExecute = false };
            psi.ArgumentList.Add(subcommand);
            psi.ArgumentList.Add(plistPath);
            using var p = Process.Start(psi);
            p?.WaitForExit(3000);
        }
        catch { }
    }
}
