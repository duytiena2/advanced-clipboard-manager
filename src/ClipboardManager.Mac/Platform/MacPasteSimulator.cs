using System;
using System.Threading.Tasks;
using ClipboardManager.Core.Models;
using ClipboardManager.Core.Platform;
using ClipboardManager.Mac.Native;

namespace ClipboardManager.Mac.Platform;

internal sealed class MacPasteSimulator : IPasteSimulator
{
    private string? _targetAppName;

    public void CaptureTarget()
    {
        _targetAppName = MacNative.GetFrontmostAppName();
    }

    public bool IsRemoteDesktopTarget
    {
        get
        {
            if (string.IsNullOrEmpty(_targetAppName)) return false;
            var name = _targetAppName.ToLowerInvariant();
            return name.Contains("teamviewer")
                || name.Contains("anydesk")
                || name.Contains("remote desktop")
                || name.Contains("parsec")
                || name.Contains("rustdesk")
                || name.Contains("ultraviewer");
        }
    }

    public void PasteIntoPreviousWindow()
    {
        if (!OperatingSystem.IsMacOS()) return;

        // Accessibility permission is required by macOS to post synthetic CGEvent keystrokes.
        if (!MacNative.AXIsProcessTrusted())
        {
            Console.WriteLine("[MacPasteSimulator] Accessibility permission not granted; item copied to clipboard.");
            return;
        }

        // Run delay off the UI thread so hiding the palette doesn't stall before Cmd+V is posted.
        _ = Task.Run(async () =>
        {
            await Task.Delay(80).ConfigureAwait(false);
            try
            {
                SendCmdV();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MacPasteSimulator] {ex.Message}");
            }
        });
    }

    public void PasteRemotePair(IClipboardWriter writer, string id, string password, bool sendReturn = false)
    {
        if (!OperatingSystem.IsMacOS()) return;

        if (!MacNative.AXIsProcessTrusted())
        {
            Console.WriteLine("[MacPasteSimulator] Accessibility permission not granted; skipping remote auto-fill.");
            return;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(80).ConfigureAwait(false);
            try
            {
                // 1. Paste ID
                writer.Write(new ClipboardPayload { Text = id, IsSensitive = false });
                SendCmdV();
                await Task.Delay(100).ConfigureAwait(false);

                // 2. Press Tab (kVK_Tab = 0x30)
                SendKey(0x30);
                await Task.Delay(100).ConfigureAwait(false);

                // 3. Paste Password (marked sensitive so concealed/transient pasteboard markers are set)
                writer.Write(new ClipboardPayload { Text = password, IsSensitive = true });
                SendCmdV();

                if (sendReturn)
                {
                    await Task.Delay(100).ConfigureAwait(false);
                    SendKey(0x24); // kVK_Return = 0x24
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MacPasteSimulator] {ex.Message}");
            }
        });
    }

    private static void SendCmdV()
    {
        var keyDown = MacNative.CGEventCreateKeyboardEvent(IntPtr.Zero, MacNative.kVK_ANSI_V, true);
        var keyUp = MacNative.CGEventCreateKeyboardEvent(IntPtr.Zero, MacNative.kVK_ANSI_V, false);
        try
        {
            if (keyDown != IntPtr.Zero && keyUp != IntPtr.Zero)
            {
                MacNative.CGEventSetFlags(keyDown, MacNative.kCGEventFlagMaskCommand);
                MacNative.CGEventSetFlags(keyUp, MacNative.kCGEventFlagMaskCommand);

                MacNative.CGEventPost(MacNative.kCGHIDEventTap, keyDown);
                MacNative.CGEventPost(MacNative.kCGHIDEventTap, keyUp);
            }
        }
        finally
        {
            if (keyDown != IntPtr.Zero) MacNative.CFRelease(keyDown);
            if (keyUp != IntPtr.Zero) MacNative.CFRelease(keyUp);
        }
    }

    private static void SendKey(ushort vk)
    {
        var keyDown = MacNative.CGEventCreateKeyboardEvent(IntPtr.Zero, vk, true);
        var keyUp = MacNative.CGEventCreateKeyboardEvent(IntPtr.Zero, vk, false);
        try
        {
            if (keyDown != IntPtr.Zero && keyUp != IntPtr.Zero)
            {
                MacNative.CGEventPost(MacNative.kCGHIDEventTap, keyDown);
                MacNative.CGEventPost(MacNative.kCGHIDEventTap, keyUp);
            }
        }
        finally
        {
            if (keyDown != IntPtr.Zero) MacNative.CFRelease(keyDown);
            if (keyUp != IntPtr.Zero) MacNative.CFRelease(keyUp);
        }
    }
}
