using System.Windows.Forms;
using Uca.Core;

namespace Uca.Windows;

/// <summary>
/// Text entry through the clipboard: one Ctrl+V instead of hundreds of keystrokes, immune to autocorrect races
/// and keyboard layouts. The user's clipboard is restored afterwards, and our text is flagged so Windows
/// clipboard history and cloud clipboard do not keep it.
/// </summary>
public static class ClipboardPaste
{
    public static void Paste(InputService input, string text, Func<bool>? pasted)
    {
        DataObject? saved = null;
        Sta(() =>
        {
            saved = Snapshot();
            var d = new DataObject();
            d.SetText(text.Replace("\r\n", "\n").Replace("\n", "\r\n"), TextDataFormat.UnicodeText);
            MarkPrivate(d);
            Clipboard.SetDataObject(d, copy: true, retryTimes: 10, retryDelay: 30);
        });
        try
        {
            input.Keys(KeySyntax.Parse("Ctrl+V"));
            // The app reads the clipboard while handling the paste; restoring too early would paste the old content.
            var until = Environment.TickCount64 + 1200;
            Thread.Sleep(120);
            while (pasted is not null && !pasted() && Environment.TickCount64 < until) Thread.Sleep(40);
            if (pasted is null) Thread.Sleep(180);
        }
        finally
        {
            Sta(() =>
            {
                if (saved is { } s && s.GetFormats(false).Length > 0)
                {
                    MarkPrivate(s);
                    Clipboard.SetDataObject(s, copy: true, retryTimes: 10, retryDelay: 30);
                }
                else Clipboard.Clear();
            });
        }
    }

    static DataObject? Snapshot()
    {
        IDataObject? cur;
        try { cur = Clipboard.GetDataObject(); }
        catch (System.Runtime.InteropServices.ExternalException) { return null; }
        if (cur is null) return null;
        var copy = new DataObject();
        foreach (var f in cur.GetFormats(false))
        {
            try
            {
                if (cur.GetData(f, false) is { } v) copy.SetData(f, v);
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or OutOfMemoryException or NotSupportedException
                                           or System.Runtime.InteropServices.COMException) { /* exotic format: skip */ }
        }
        return copy;
    }

    static void MarkPrivate(DataObject d)
    {
        // Documented opt-outs honoured by Windows clipboard history and cloud clipboard.
        d.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream([0, 0, 0, 0]));
        d.SetData("CanIncludeInClipboardHistory", new MemoryStream([0, 0, 0, 0]));
        d.SetData("CanUploadToCloudClipboard", new MemoryStream([0, 0, 0, 0]));
    }

    static void Sta(Action a)
    {
        Exception? err = null;
        var t = new Thread(() =>
        {
            try { a(); }
            catch (Exception ex) { err = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(5000);
        if (err is not null) throw new UcaException(ErrorCodes.ActionFailed, $"clipboard busy: {err.Message}", retryable: true);
    }
}
