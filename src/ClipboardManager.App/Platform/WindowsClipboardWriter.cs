using System;
using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Media.Imaging;
using ClipboardManager.App.Native;
using ClipboardManager.Core.Models;
using ClipboardManager.Core.Platform;
using WpfClipboard = System.Windows.Clipboard;

namespace ClipboardManager.App.Platform;

internal sealed class WindowsClipboardWriter : IClipboardWriter
{
    public void Write(ClipboardPayload payload)
    {
        var data = new DataObject();
        if (payload.ImagePng is { Length: > 0 } png)
        {
            using var ms = new MemoryStream(png);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            data.SetImage(bmp);
        }
        else if (payload.Files is { Count: > 0 } files)
        {
            var list = new StringCollection();
            foreach (var f in files) list.Add(f);
            data.SetFileDropList(list);
        }
        else
        {
            data.SetText(payload.Text ?? "", TextDataFormat.UnicodeText);
            // Raw CF_HTML exactly as captured; WPF writes it back as UTF-8, so its byte offsets stay valid.
            if (!string.IsNullOrEmpty(payload.Html)) data.SetData(DataFormats.Html, payload.Html);
            if (!string.IsNullOrEmpty(payload.Rtf)) data.SetData(DataFormats.Rtf, payload.Rtf);
        }

        if (payload.IsSensitive)
        {
            // Keep secrets out of Windows' own clipboard history, cloud clipboard, and other clipboard monitors.
            data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(BitConverter.GetBytes(1)));
            data.SetData("CanIncludeInClipboardHistory", new MemoryStream(BitConverter.GetBytes(0)));
            data.SetData("CanUploadToCloudClipboard", new MemoryStream(BitConverter.GetBytes(0)));
        }
        SetWithRetry(data);
    }

    public void WriteText(string text)
    {
        var data = new DataObject();
        data.SetText(text, TextDataFormat.UnicodeText);
        SetWithRetry(data);
    }

    private static void SetWithRetry(DataObject data)
    {
        for (int attempt = 0; ; attempt++)
        {
            ClipboardSelfWrite.Begin();
            uint seq = ClipboardSelfWrite.LastSequence;
            try
            {
                WpfClipboard.SetDataObject(data, copy: true);
                seq = NativeMethods.GetClipboardSequenceNumber();
                return;
            }
            catch (COMException) when (attempt < 4)
            {
                // Keep retry sleep short so a WH_KEYBOARD_LL hook on the UI thread is never timed out by Windows.
                Thread.Sleep(15 + 10 * attempt);
            }
            finally
            {
                ClipboardSelfWrite.End(seq);
            }
        }
    }
}
