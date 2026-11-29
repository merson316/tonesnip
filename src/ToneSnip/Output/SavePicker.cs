using Windows.Storage;
using Windows.Storage.Pickers;

namespace ToneSnip.App.Output;

/// <summary>The "Save as" dialog the editor and a pin share: it opens on the settings' save folder and offers PNG and
/// JPEG, and the HDR types when the snip has HDR data.</summary>
internal static class SavePicker
{
    /// <summary>Shows the dialog over <paramref name="owner"/>. Null when it was cancelled or failed; failures are logged
    /// under <paramref name="what"/>.</summary>
    public static async Task<StorageFile?> PickAsync(IntPtr owner, string name, bool hdr, string what)
    {
        StorageFile? placeholder = await SuggestedFile(name, what);
        StorageFile? file = await Pick(owner, hdr, name, placeholder, what);
        await DropPlaceholder(placeholder, file?.Path, what);
        return file;
    }

    /// <summary>
    /// The folder and name the dialog opens on. The picker has no arbitrary start folder, only
    /// <see cref="PickerLocationId"/> and <c>SuggestedSaveFile</c>, so the settings' save folder is reached through a
    /// placeholder file, removed by <see cref="DropPlaceholder"/> if still empty. Null falls back to Pictures.
    /// </summary>
    private static async Task<StorageFile?> SuggestedFile(string name, string what)
    {
        try
        {
            string folder = App.Current.Settings.ResolvedSaveFolder(AppPaths.Pictures);
            Directory.CreateDirectory(folder);
            StorageFolder dir = await StorageFolder.GetFolderFromPathAsync(folder);
            return await dir.CreateFileAsync(name, CreationCollisionOption.OpenIfExists);   // never truncates an existing file
        }
        catch (Exception ex) { App.Current.Log.Warn($"{what} folder: " + ex.Message); return null; }
    }

    /// <summary>Deletes the placeholder when nothing was written to it — the user cancelled, or saved under another
    /// name. A placeholder that opened an existing file is not empty and is left alone.</summary>
    private static async Task DropPlaceholder(StorageFile? placeholder, string? chosenPath, string what)
    {
        if (placeholder == null) return;
        if (chosenPath != null && string.Equals(chosenPath, placeholder.Path, StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            if ((await placeholder.GetBasicPropertiesAsync()).Size == 0) await placeholder.DeleteAsync(StorageDeleteOption.PermanentDelete);
        }
        catch (Exception ex) { App.Current.Log.Warn($"{what} placeholder: " + ex.Message); }
    }

    private static FileSavePicker Build(IntPtr owner, bool hdr, string name, StorageFile? suggested)
    {
        var picker = new FileSavePicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary, SuggestedFileName = name };
        picker.FileTypeChoices.Add("PNG image", new List<string> { ".png" });
        picker.FileTypeChoices.Add("JPEG image", new List<string> { ".jpg" });
        if (hdr)
        {
            picker.FileTypeChoices.Add("JPEG XR (HDR)", new List<string> { ".jxr" });
            picker.FileTypeChoices.Add("PNG (HDR, 16-bit)", new List<string> { ".hdr.png" });
            picker.FileTypeChoices.Add("JPEG with gain map (HDR)", new List<string> { ".hdr.jpg" });
        }
        if (suggested != null) picker.SuggestedSaveFile = suggested;
        WinRT.Interop.InitializeWithWindow.Initialize(picker, owner);
        return picker;
    }

    /// <summary>Shows the picker. <c>FileTypeChoices.Add</c> validates nothing, so if <c>PickSaveFileAsync</c> rejects
    /// the two-part HDR extensions, retry once with the SDR types only.</summary>
    private static async Task<StorageFile?> Pick(IntPtr owner, bool hdr, string name, StorageFile? suggested, string what)
    {
        try { return await Build(owner, hdr, name, suggested).PickSaveFileAsync(); }
        catch (Exception ex)
        {
            if (!hdr) { App.Current.Log.Warn($"{what}: " + ex.Message); return null; }
            App.Current.Log.Warn($"{what}: the HDR file types were rejected ({ex.Message}); retrying with PNG and JPEG only");
            try { return await Build(owner, hdr: false, name, suggested).PickSaveFileAsync(); }
            catch (Exception retry) { App.Current.Log.Warn($"{what}: " + retry.Message); return null; }
        }
    }
}
