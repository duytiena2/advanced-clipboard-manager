using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using ClipboardManager.Core.Models;
using ClipboardManager.Core.Platform;
using ClipboardManager.Mac.Native;

namespace ClipboardManager.Mac.Platform;

internal sealed class MacClipboardWriter : IClipboardWriter
{
    private static IClipboard? GetClipboard()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            return desktop.MainWindow?.Clipboard;
        }
        return null;
    }

    public void Write(ClipboardPayload payload)
    {
        if (payload.ImagePng is { Length: > 0 } && OperatingSystem.IsMacOS())
        {
            WriteImage(payload.ImagePng, payload.IsSensitive);
        }
        else if (payload.Files is { Count: > 0 } && OperatingSystem.IsMacOS())
        {
            WriteFiles(payload.Files, payload.IsSensitive);
        }
        else if (payload.Text is not null)
        {
            WriteTextWithFormatting(payload.Text, payload.Html, payload.Rtf, payload.IsSensitive);
        }
    }

    public void WriteText(string text) => WriteTextWithFormatting(text, null, null, isSensitive: false);

    public void WriteTextWithFormatting(string text, string? html, string? rtf, bool isSensitive = false)
    {
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                var pool = MacNative.objc_autoreleasePoolPush();
                try
                {
                    var pb = MacNative.objc_msgSend(MacNative.objc_getClass("NSPasteboard"), MacNative.sel_registerName("generalPasteboard"));
                    if (pb != IntPtr.Zero)
                    {
                        MacNative.objc_msgSend(pb, MacNative.sel_registerName("clearContents"));
                        var selSetString = MacNative.sel_registerName("setString:forType:");
                        var selSetData = MacNative.sel_registerName("setData:forType:");

                        MacNative.objc_msgSend(pb, selSetString, MacNative.CreateNSString(text), MacNative.CreateNSString("public.utf8-plain-text"));

                        if (!isSensitive && !string.IsNullOrEmpty(html))
                        {
                            var nsHtmlData = CreateNSData(Encoding.UTF8.GetBytes(html));
                            if (nsHtmlData != IntPtr.Zero)
                                MacNative.objc_msgSend(pb, selSetData, nsHtmlData, MacNative.CreateNSString("public.html"));
                        }

                        if (!isSensitive && !string.IsNullOrEmpty(rtf))
                        {
                            var nsRtfData = CreateNSData(Encoding.UTF8.GetBytes(rtf));
                            if (nsRtfData != IntPtr.Zero)
                                MacNative.objc_msgSend(pb, selSetData, nsRtfData, MacNative.CreateNSString("public.rtf"));
                        }

                        if (isSensitive) MarkSensitive(pb, selSetData);
                        MacClipboardSelfWrite.LastChangeCount = MacNative.objc_msgSend_long(pb, MacNative.sel_registerName("changeCount"));
                        return;
                    }
                }
                finally
                {
                    MacNative.objc_autoreleasePoolPop(pool);
                }
            }

            var cb = GetClipboard();
            if (cb is not null) _ = cb.SetTextAsync(text);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MacClipboardWriter] WriteText error: {ex.Message}");
        }
    }

    public void WriteFiles(IReadOnlyList<string> files, bool isSensitive = false)
    {
        if (!OperatingSystem.IsMacOS() || files.Count == 0) return;

        var pool = MacNative.objc_autoreleasePoolPush();
        try
        {
            var pb = MacNative.objc_msgSend(MacNative.objc_getClass("NSPasteboard"), MacNative.sel_registerName("generalPasteboard"));
            if (pb == IntPtr.Zero) return;

            MacNative.objc_msgSend(pb, MacNative.sel_registerName("clearContents"));

            // Populate NSMutableArray of file paths for NSFilenamesPboardType and plain text fallback.
            var arrCls = MacNative.objc_getClass("NSMutableArray");
            var arr = MacNative.objc_msgSend(arrCls, MacNative.sel_registerName("arrayWithCapacity:"), (IntPtr)files.Count);
            var selAddObj = MacNative.sel_registerName("addObject:");
            foreach (var f in files)
            {
                var ns = MacNative.CreateNSString(f);
                if (ns != IntPtr.Zero) MacNative.objc_msgSend(arr, selAddObj, ns);
            }
            MacNative.objc_msgSend(pb, MacNative.sel_registerName("setPropertyList:forType:"), arr, MacNative.CreateNSString("NSFilenamesPboardType"));
            MacNative.objc_msgSend(pb, MacNative.sel_registerName("setString:forType:"),
                MacNative.CreateNSString(string.Join("\n", files)), MacNative.CreateNSString("public.utf8-plain-text"));

            if (isSensitive) MarkSensitive(pb, MacNative.sel_registerName("setData:forType:"));
            MacClipboardSelfWrite.LastChangeCount = MacNative.objc_msgSend_long(pb, MacNative.sel_registerName("changeCount"));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MacClipboardWriter] WriteFiles error: {ex.Message}");
        }
        finally
        {
            MacNative.objc_autoreleasePoolPop(pool);
        }
    }

    public void WriteImage(byte[] png, bool isSensitive = false)
    {
        if (!OperatingSystem.IsMacOS() || png is null || png.Length == 0) return;

        var pool = MacNative.objc_autoreleasePoolPush();
        try
        {
            var pb = MacNative.objc_msgSend(MacNative.objc_getClass("NSPasteboard"), MacNative.sel_registerName("generalPasteboard"));
            if (pb == IntPtr.Zero) return;

            MacNative.objc_msgSend(pb, MacNative.sel_registerName("clearContents"));

            var nsData = CreateNSData(png);
            if (nsData != IntPtr.Zero)
            {
                var selSetData = MacNative.sel_registerName("setData:forType:");
                MacNative.objc_msgSend(pb, selSetData, nsData, MacNative.CreateNSString("public.png"));
                if (isSensitive) MarkSensitive(pb, selSetData);
            }
            MacClipboardSelfWrite.LastChangeCount = MacNative.objc_msgSend_long(pb, MacNative.sel_registerName("changeCount"));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MacClipboardWriter] WriteImage error: {ex.Message}");
        }
        finally
        {
            MacNative.objc_autoreleasePoolPop(pool);
        }
    }

    /// <summary>Marks pasteboard items concealed/transient so Apple Universal Clipboard (iCloud Handoff) &amp; other monitors skip them.</summary>
    private static void MarkSensitive(IntPtr pb, IntPtr selSetData)
    {
        var emptyData = MacNative.objc_msgSend(MacNative.objc_getClass("NSData"), MacNative.sel_registerName("data"));
        if (emptyData == IntPtr.Zero) return;
        MacNative.objc_msgSend(pb, selSetData, emptyData, MacNative.CreateNSString("org.nspasteboard.ConcealedType"));
        MacNative.objc_msgSend(pb, selSetData, emptyData, MacNative.CreateNSString("org.nspasteboard.TransientType"));
    }

    private static IntPtr CreateNSData(byte[] bytes)
    {
        if (bytes.Length == 0) return IntPtr.Zero;
        GCHandle handle = default;
        try
        {
            handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            IntPtr pBytes = handle.AddrOfPinnedObject();
            var clsData = MacNative.objc_getClass("NSData");
            var selDataWithBytes = MacNative.sel_registerName("dataWithBytes:length:");
            return MacNative.objc_msgSend(clsData, selDataWithBytes, pBytes, (IntPtr)bytes.Length);
        }
        finally
        {
            if (handle.IsAllocated) handle.Free();
        }
    }
}
