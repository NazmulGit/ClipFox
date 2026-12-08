using System.IO;
using System.Text;
using System.Windows;
using ClipFox.App.Infrastructure;
using ClipFox.App.Services;
using ClipFox.Core;
using Microsoft.Win32;

namespace ClipFox.App.UI;

/// <summary>Clip commands shared by Quick Paste, the tray menu, desktop notes and hotkeys. UI thread only.</summary>
internal static class ClipActions
{
    private static ClipStore Store => AppServices.Store;

    public static Task Paste(IReadOnlyList<long> ids, PasteFormat? format, TextTransform? transform, IntPtr target) =>
        AppServices.PasteImpl?.PasteClipsAsync(ids, format, transform, target) ?? Task.CompletedTask;

    public static Task PasteStitched(IReadOnlyList<long> ids, StitchDirection dir, IntPtr target) =>
        AppServices.PasteImpl?.PasteStitchedAsync(ids, dir, target) ?? Task.CompletedTask;

    public static async Task Copy(IReadOnlyList<long> ids, PasteFormat format = PasteFormat.Original, TextTransform? transform = null)
    {
        if (AppServices.PasteImpl is { } p && await p.CopyClipsAsync(ids, format, transform))
            AppServices.ShowMessage(ids.Count == 1 ? "Copied" : $"Copied {ids.Count} clips");
    }

    /// <summary>Unlocks first if the clip is a locked note and the vault is locked. Returns false if the user declined.</summary>
    public static async Task<bool> EnsureReadable(long id, string reason, Window? owner)
    {
        var c = Store.Clip(id);
        if (c is null) return false;
        if (!c.IsLocked) return true;
        if (Store.VaultKey is not null) { AppServices.Vault.NoteActivity(); return true; }
        return await AppServices.Vault.RequestUnlockAsync(reason, owner);
    }

    // ------------------------------------------------------------------ delete

    public static async Task<int> Delete(IReadOnlyList<long> ids, Window? owner)
    {
        if (ids.Count == 0) return 0;
        var clips = ids.Select(Store.Clip).Where(c => c is not null).Select(c => c!).ToList();
        var locked = clips.Where(c => c.IsLocked).Select(c => c.Id).ToList();
        var normal = clips.Where(c => !c.IsLocked).Select(c => c.Id).ToList();
        int deleted = 0;
        if (normal.Count > 0)
        {
            bool groups = clips.Any(c => c.IsGroup && !c.IsLocked);
            if (AppServices.Ui.PromptWhenDeleting || groups)
            {
                string title = groups
                    ? (normal.Count == 1 ? "Delete group?" : $"Delete {normal.Count} items?")
                    : (normal.Count == 1 ? "Delete this clip?" : $"Delete {normal.Count} clips?");
                string msg = groups ? "Clips inside a deleted group move to the top level." : "This can't be undone.";
                if (!Dialogs.Confirm(owner, title, msg, "Delete", danger: true)) return 0;
            }
            deleted += Store.Delete(normal);
            foreach (var id in normal) { ThumbnailCache.Invalidate(id); StickyNotes.Forget(id); }
        }
        if (locked.Count > 0)
        {
            bool go = Dialogs.Confirm(owner,
                locked.Count == 1 ? "This note is locked" : $"{locked.Count} notes are locked",
                "Locked notes are protected from deletion. To delete them anyway, unlock and confirm.",
                "Unlock and delete…", "Keep");
            if (go)
            {
                int n = await AppServices.Vault.DeleteLockedAsync(locked, owner);
                foreach (var id in locked) { ThumbnailCache.Invalidate(id); StickyNotes.Forget(id); }
                deleted += n;
            }
        }
        return deleted;
    }

    // ------------------------------------------------------------------ lock

    public static async Task ToggleLock(IReadOnlyList<long> ids, Window? owner)
    {
        var clips = ids.Select(Store.Clip).Where(c => c is { IsGroup: false }).Select(c => c!).ToList();
        if (clips.Count == 0) return;
        if (clips.All(c => c.IsLocked)) await AppServices.Vault.RemoveLockAsync(clips.Select(c => c.Id).ToList(), owner);
        else await AppServices.Vault.LockClipsAsync(clips.Where(c => !c.IsLocked).Select(c => c.Id).ToList(), owner);
    }

    // ------------------------------------------------------------------ windows

    public static void NewClip(Window? owner = null) => new ClipEditorWindow(null, noteMode: false).ShowAndActivate();
    public static void NewStickyNote() => new ClipEditorWindow(null, noteMode: true).ShowAndActivate();

    public static async Task Edit(long id, Window? owner)
    {
        if (Store.Clip(id) is not { IsGroup: false } c) return;
        if (!await EnsureReadable(id, "edit a locked note", owner)) return;
        new ClipEditorWindow(id, noteMode: c.SourceApp == ClipRow.NoteSourceApp).ShowAndActivate();
    }

    public static async Task Preview(long id, Window? owner)
    {
        if (Store.Clip(id) is not { IsGroup: false }) return;
        if (!await EnsureReadable(id, "preview a locked note", owner)) return;
        PreviewWindow.ShowFor(id);
    }

    public static async Task Properties(long id, Window? owner)
    {
        if (Store.Clip(id) is null) return;
        if (!await EnsureReadable(id, "open a locked note's properties", owner)) return;
        new PropertiesWindow(id).ShowAndActivate();
    }

    public static async Task ShowAsDesktopNote(long id, Window? owner)
    {
        if (Store.Clip(id) is not { IsGroup: false }) return;
        StickyNotes.Show(id);
        await Task.CompletedTask;
    }

    // ------------------------------------------------------------------ groups

    public static long? NewGroup(long parentId, Window? owner, IReadOnlyList<long>? moveIds = null)
    {
        var name = Dialogs.Prompt(owner, moveIds is { Count: > 0 } ? "New group from selection" : "New group", "Group name:", "New Group", ok: "Create");
        if (string.IsNullOrWhiteSpace(name)) return null;
        var id = Store.CreateGroup(name.Trim(), parentId);
        if (moveIds is { Count: > 0 }) Store.Move(moveIds.Where(x => x != id), id);
        AppServices.ShowMessage($"Group \"{name.Trim()}\" created");
        return id;
    }

    public static void RenameGroup(long id, Window? owner)
    {
        if (Store.Clip(id) is not { IsGroup: true } g) return;
        var name = Dialogs.Prompt(owner, "Rename group", "Group name:", g.Text, ok: "Rename");
        if (string.IsNullOrWhiteSpace(name)) return;
        g.Text = name.Trim();
        Store.Update(g);
    }

    // ------------------------------------------------------------------ save as

    public static async Task SaveAs(IReadOnlyList<long> ids, Window? owner)
    {
        var usable = new List<long>();
        foreach (var id in ids)
        {
            if (Store.Clip(id) is not { IsGroup: false }) continue;
            if (!await EnsureReadable(id, "save a locked note", owner)) return;
            usable.Add(id);
        }
        if (usable.Count == 0) return;
        using var _ = AppServices.SuppressPopupAutoHide();
        if (usable.Count == 1)
        {
            var id = usable[0];
            var types = Store.FormatTypes(id).Select(t => t.Type).ToHashSet();
            var options = new List<(string Filter, string Ext, Func<long, byte[]?> Make)>();
            if (types.Overlaps(ClipTypes.ImageTypes)) options.Add(("PNG image (*.png)|*.png", ".png", ImageBytes));
            if (types.Contains(ClipTypes.Rtf)) options.Add(("Rich Text (*.rtf)|*.rtf", ".rtf", i => Store.Data(i, ClipTypes.Rtf)));
            if (types.Contains(ClipTypes.Html)) options.Add(("HTML (*.html)|*.html", ".html", HtmlFile));
            options.Add(("Markdown (*.md)|*.md", ".md", i => TextAs(i, PasteFormat.Markdown)));
            options.Add(("Plain text (*.txt)|*.txt", ".txt", i => TextAs(i, PasteFormat.PlainText)));
            var dlg = new SaveFileDialog
            {
                Title = "Save clip as",
                FileName = DragOut.SafeFileName(Store.Clip(id)?.Text),
                Filter = string.Join("|", options.Select(o => o.Filter)),
                AddExtension = true,
                OverwritePrompt = true,
            };
            if (dlg.ShowDialog(owner) != true) return;
            var opt = options[Math.Clamp(dlg.FilterIndex - 1, 0, options.Count - 1)];
            var bytes = opt.Make(id);
            if (bytes is null) { AppServices.ShowMessage("This clip has no content in that format"); return; }
            try { File.WriteAllBytes(dlg.FileName, bytes); AppServices.ShowMessage("Saved"); }
            catch (Exception ex) { Log.Error("Save as failed", ex); Dialogs.Info(owner, "Save", "The file couldn't be saved."); }
            return;
        }

        var folderDlg = new OpenFolderDialog { Title = "Choose a folder for the clips" };
        if (folderDlg.ShowDialog(owner) != true) return;
        int written = 0;
        foreach (var id in usable)
        {
            var types = Store.FormatTypes(id).Select(t => t.Type).ToHashSet();
            bool image = types.Overlaps(ClipTypes.ImageTypes) && !types.Contains(ClipTypes.PlainText);
            var bytes = image ? ImageBytes(id) : TextAs(id, PasteFormat.PlainText);
            if (bytes is null) continue;
            var path = UniquePath(folderDlg.FolderName, DragOut.SafeFileName(Store.Clip(id)?.Text), image ? ".png" : ".txt");
            try { File.WriteAllBytes(path, bytes); written++; }
            catch (Exception ex) { Log.Error("Save as failed", ex); }
        }
        AppServices.ShowMessage($"Saved {written} file{(written == 1 ? "" : "s")}");
    }

    private static string UniquePath(string dir, string name, string ext)
    {
        var p = Path.Combine(dir, name + ext);
        for (int i = 2; File.Exists(p) && i < 10_000; i++) p = Path.Combine(dir, $"{name} ({i}){ext}");
        return p;
    }

    private static byte[]? ImageBytes(long id)
    {
        foreach (var t in ClipTypes.ImageTypes)
            if (Store.Data(id, t) is { } d) return ImageConvert.ToPng(d);
        return null;
    }

    private static byte[]? HtmlFile(long id)
    {
        var frag = Store.Data(id, ClipTypes.Html);
        if (frag is null) return null;
        var html = "<!DOCTYPE html>\n<html><head><meta charset=\"utf-8\"></head><body>\n" + Encoding.UTF8.GetString(frag) + "\n</body></html>\n";
        return Encoding.UTF8.GetBytes(html);
    }

    private static byte[]? TextAs(long id, PasteFormat format)
    {
        var payload = PasteService.Build(new[] { id }, format, null);
        return payload?.Text is { } t ? Encoding.UTF8.GetBytes(t) : null;
    }
}
