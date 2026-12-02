using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using LegendaryExplorer.SharedUI.Bases;
using LegendaryExplorer.Tools.LevelEditor;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>
/// Asks for the name of a new material or instance and the package path it goes in, saying in the dialog why one can't be made there
/// </summary>
public partial class MaterialSaveAsDialog : TrackingNotifyPropertyChangedWindowBase
{
    private readonly Action<string> check;
    private string target;

    private MaterialSaveAsDialog(string title, string name, string path, Action<string> check)
        : base("Material Save As Dialog", false, followAppTheme: false)
    {
        this.check = check;
        InitializeComponent();
        Title = title;
        NameBox.Text = name;
        PathBox.Text = path;
        EditorTitleBar.Apply(this);
        Loaded += (_, _) =>
        {
            NameBox.Focus();
            NameBox.SelectAll();
        };
    }

    /// <summary>
    /// What <see cref="NewExportPath.Parse"/> reads for the name and path entered, once <paramref name="check"/> (which throws if it can't be made) accepts
    /// it; null if cancelled
    /// </summary>
    public static string Ask(Window owner, string title, string name, string path, Action<string> check)
    {
        var dialog = new MaterialSaveAsDialog(title, name, path, check) { Owner = owner };
        return dialog.ShowDialog() == true ? dialog.target : null;
    }

    /// <summary>
    /// The first of <paramref name="name"/>, name2, name3… that <paramref name="check"/> accepts in <paramref name="path"/>, or name if none of the first few
    /// is (the dialog it's suggested in says why not)
    /// </summary>
    public static string FreeName(string name, string path, Action<string> check)
    {
        for (int i = 1; i <= 20; i++)
        {
            string candidate = i == 1 ? name : $"{name}{i}";
            try
            {
                check(NewExportPath.Combine(candidate, path));
                return candidate;
            }
            catch (ArgumentException) { }
        }
        return name;
    }

    /// <summary>
    /// Where a copy of a stock material goes by default: the Materials package of the mod the file is in, named for its DLC_MOD_ folder (whose
    /// characters that can't be in a name become underscores), or a placeholder for the mod's name
    /// </summary>
    public static string StockCopyPath(string filePath)
    {
        const string dlcPrefix = "DLC_";
        const string modFolderPrefix = dlcPrefix + "MOD_";
        string modFolder = Path.GetDirectoryName(filePath ?? "")?.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .LastOrDefault(folder => folder.Length > modFolderPrefix.Length && folder.StartsWith(modFolderPrefix, StringComparison.OrdinalIgnoreCase));
        string mod = modFolder == null ? "Your_Mod_Name_Here" :
            new string(modFolder[dlcPrefix.Length..].Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_').ToArray());
        return $"{mod}.{NewExportPath.DefaultPackage}";
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string typed = NewExportPath.Combine(NameBox.Text, PathBox.Text);
            check(typed);
            target = typed;
            DialogResult = true;
        }
        //as a save that fails says why, rather than ending the editor
        catch (Exception error)
        {
            Error.Text = error.Message;
            Error.Visibility = Visibility.Visible;
        }
    }

    //what it says is about what was entered before
    private void Field_TextChanged(object sender, TextChangedEventArgs e) => Error.Visibility = Visibility.Collapsed;
}
