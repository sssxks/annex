using System;
using System.IO;
using System.Windows.Forms;

static class Test
{
    public static void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }

    public static bool Refused<T>(Action action) where T : Exception
    {
        try { action(); return false; } catch (T) { return true; }
    }

    public static bool Refused<T1, T2>(Action action) where T1 : Exception where T2 : Exception
    {
        try { action(); return false; } catch (T1) { return true; } catch (T2) { return true; }
    }

    public static TempDir Temp(string tag) => new TempDir(tag);

    public static T Find<T>(Control parent, Func<T, bool> match = null) where T : Control
    {
        foreach (Control c in parent.Controls) {
            if (c is T typed && (match == null || match(typed))) return typed;
            T found = Find(c, match);
            if (found != null) return found;
        }
        if (parent is Form form) {
            foreach (Form owned in form.OwnedForms) {
                T found = Find(owned, match);
                if (found != null) return found;
            }
        }
        return null;
    }

    public static bool HasText(Control parent, string text)
    {
        if (parent.Text == text) return true;
        foreach (Control c in parent.Controls) if (HasText(c, text)) return true;
        if (parent is Form form) foreach (Form owned in form.OwnedForms) if (HasText(owned, text)) return true;
        return false;
    }
}

sealed class TempDir : IDisposable
{
    public readonly string Root;

    public TempDir(string tag)
    {
        Root = Path.Combine(Path.GetTempPath(), "annex-" + tag + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public static implicit operator string(TempDir dir) => dir.Root;

    public void Dispose()
    {
        if (!Directory.Exists(Root)) return;
        try {
            foreach (string file in Directory.GetFiles(Root, "*", SearchOption.AllDirectories))
                if ((File.GetAttributes(file) & FileAttributes.ReadOnly) == FileAttributes.ReadOnly) File.SetAttributes(file, FileAttributes.Normal);
        } catch { }
        Directory.Delete(Root, true);
    }
}
