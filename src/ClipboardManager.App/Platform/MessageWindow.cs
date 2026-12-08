using System;
using ClipboardManager.App.Native;
using WinForms = System.Windows.Forms;

namespace ClipboardManager.App.Platform;

/// <summary>Invisible message-only window used to receive WM_CLIPBOARDUPDATE and WM_HOTKEY without initializing WPF rendering.</summary>
internal sealed class MessageWindow : WinForms.NativeWindow, IDisposable
{
    public event Func<int, IntPtr, IntPtr, bool>? Message;

    public MessageWindow(string name)
    {
        CreateHandle(new WinForms.CreateParams
        {
            Caption = name,
            Parent = NativeMethods.HWND_MESSAGE,
        });
    }

    protected override void WndProc(ref WinForms.Message m)
    {
        if (Message is not null && Message(m.Msg, m.WParam, m.LParam))
        {
            m.Result = IntPtr.Zero;
            return;
        }
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (Handle != IntPtr.Zero)
        {
            DestroyHandle();
        }
    }
}
