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
    /// <summary>
    /// Pastes text and puts the user's clipboard back. Returns false, without touching anything, when the user's
    /// clipboard cannot be saved first (another app holds it or renders slowly): the caller types instead.
    /// </summary>
    public static bool Paste(InputService input, string text, Func<bool>? pasted)
    {
        DataObject? saved = null;
        bool readable = false;
        bool ours = Sta(gaveUp =>
        {
            (readable, saved) = Snapshot();
            // Never replace a clipboard we could not save, nor one we no longer wait for (it would land after our restore).
            if (!readable || gaveUp()) return;
            var d = new DataObject();
            d.SetText(text.Replace("\r\n", "\n").Replace("\n", "\r\n"), TextDataFormat.UnicodeText);
            MarkPrivate(d);
            // Noted first: if UCA dies before the restore below, the restarted daemon tells the user their clipboard is gone.
            input.Burst?.ClipboardSwapped(true);
            Clipboard.SetDataObject(d, copy: true, retryTimes: 10, retryDelay: 30);
        });
        if (!ours || !readable) { input.Burst?.ClipboardSwapped(false); return false; }
        try
        {
            input.Keys(KeySyntax.Parse("Ctrl+V"));
            // The app reads the clipboard while handling the paste; restoring too early would paste the old content.
            var until = Environment.TickCount64 + 1200;
            Thread.Sleep(120);
            // The shield stays up meanwhile: a Ctrl+V of the user's going through live now would paste our text.
            while (pasted is not null && !pasted() && Environment.TickCount64 < until) { input.Beat(); Thread.Sleep(40); }
            if (pasted is null) Thread.Sleep(180);
            input.Beat(); // ...and while their clipboard is put back
        }
        finally
        {
            // Best effort: the text is already pasted, so a busy clipboard here must not turn the paste into an error.
            if (Sta(_ =>
            {
                if (saved is { } s && s.GetFormats(false).Length > 0)
                {
                    MarkPrivate(s);
                    Clipboard.SetDataObject(s, copy: true, retryTimes: 10, retryDelay: 30);
                }
                else Clipboard.Clear(); // it was empty before
            })) input.Burst?.ClipboardSwapped(false);
        }
        return true;
    }

    /// <summary>(could read, copy): could read = false when the clipboard is locked or unreadable.</summary>
    static (bool, DataObject?) Snapshot()
    {
        IDataObject? cur;
        try { cur = Clipboard.GetDataObject(); }
        catch (System.Runtime.InteropServices.ExternalException) { return (false, null); }
        if (cur is null) return (true, null);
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
        return (true, copy);
    }

    static void MarkPrivate(DataObject d)
    {
        // Documented opt-outs honoured by Windows clipboard history and cloud clipboard.
        d.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream([0, 0, 0, 0]));
        d.SetData("CanIncludeInClipboardHistory", new MemoryStream([0, 0, 0, 0]));
        d.SetData("CanUploadToCloudClipboard", new MemoryStream([0, 0, 0, 0]));
    }

    /// <summary>
    /// Runs clipboard work on an STA thread. False when it did not finish in 5 s or failed; the body gets a "caller gave
    /// up" check so a late finish changes nothing.
    /// </summary>
    static bool Sta(Action<Func<bool>> a)
    {
        int gaveUp = 0;
        bool ok = false;
        var t = new Thread(() =>
        {
            try { a(() => Volatile.Read(ref gaveUp) == 1); ok = true; }
            catch (Exception) { /* locked by another app: reported as false */ }
        }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        if (t.Join(5000)) return ok;
        Volatile.Write(ref gaveUp, 1);
        return false;
    }
}
