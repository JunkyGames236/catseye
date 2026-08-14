using System.Text.Json;
using System.Windows.Forms;

namespace Sm3dwEditor;

/// <summary>Persisted user config: the two RomFS folders. Saved once, reused every launch
/// (like Spotlight). Lives in %AppData%\Sm3dwEditor\settings.json.</summary>
public sealed class Settings
{
    public string StageData { get; set; }
    public string ObjectData { get; set; }

    static string Dir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Sm3dwEditor");
    static string FilePath => Path.Combine(Dir, "settings.json");

    public bool Valid =>
        !string.IsNullOrEmpty(StageData) && Directory.Exists(StageData) &&
        !string.IsNullOrEmpty(ObjectData) && Directory.Exists(ObjectData);

    public static Settings Load()
    {
        try { if (File.Exists(FilePath)) return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)); }
        catch { }
        return null;
    }

    public void Save()
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>Ask the user for the two folders. Returns a valid Settings or null if cancelled.</summary>
    public static Settings Prompt(Settings existing = null)
    {
        MessageBox.Show(
            "Point the editor at your game's RomFS folders.\n\n" +
            "1) Pick your StageData folder (the levels)\n" +
            "2) Then your ObjectData folder (the models/textures)\n\n" +
            "This is saved and reused every launch — you only do it once.",
            "SM3DW Editor — RomFS setup", MessageBoxButtons.OK, MessageBoxIcon.Information);

        string stage = PickFolder("Select the StageData folder", existing?.StageData);
        if (stage == null) return null;
        
        string guess = Path.Combine(Path.GetDirectoryName(stage) ?? "", "ObjectData");
        string obj = Directory.Exists(guess) ? guess : PickFolder("Select the ObjectData folder", existing?.ObjectData);
        if (obj == null) return null;

        var s = new Settings { StageData = stage, ObjectData = obj };
        return s.Valid ? s : null;
    }

    static string PickFolder(string desc, string start)
    {
        using var d = new FolderBrowserDialog { Description = desc, UseDescriptionForTitle = true };
        if (!string.IsNullOrEmpty(start) && Directory.Exists(start)) d.SelectedPath = start;
        return d.ShowDialog() == DialogResult.OK ? d.SelectedPath : null;
    }
}
