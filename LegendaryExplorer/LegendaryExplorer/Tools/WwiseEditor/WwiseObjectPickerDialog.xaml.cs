using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using FontAwesome5;
using LegendaryExplorerCore.Sound.Wwise;

namespace LegendaryExplorer.Tools.WwiseEditor;

public sealed class WwisePickerItem
{
    public uint Id { get; init; }
    public string Name { get; init; }
    public string Category { get; init; }
    public string TypeLabel { get; init; }
    public string Subtitle { get; init; }
    public EFontAwesomeIcon Icon { get; init; }
    public Brush AccentBrush { get; init; }
    public string IdDisplay => $"{Id} (0x{Id:X8})";
    public string SearchKey { get; init; }

    public static WwisePickerItem Create(uint id, string name, string category, string typeLabel, string subtitle,
        EFontAwesomeIcon icon, Brush accentBrush)
    {
        return new WwisePickerItem
        {
            Id = id,
            Name = name,
            Category = category,
            TypeLabel = typeLabel,
            Subtitle = subtitle,
            Icon = icon,
            AccentBrush = accentBrush,
            SearchKey = $"{name} {typeLabel} {subtitle} {category} {id} 0x{id:X8}".ToLowerInvariant()
        };
    }
}

public partial class WwiseObjectPickerDialog : Window
{
    private sealed record CategoryOption(string CategoryKey, string Label);

    private readonly IReadOnlyList<WwisePickerItem> allItems;
    private readonly bool allowCustomId;
    private bool suppressingSelectionToCustomBox;

    public uint SelectedId { get; private set; }
    internal WwisePickerItem SelectedItem => ObjectListBox.SelectedItem as WwisePickerItem
        ?? (ObjectListBox.Items.Count == 1 ? ObjectListBox.Items[0] as WwisePickerItem : null);

    public WwiseObjectPickerDialog(
        string title,
        uint currentId,
        IReadOnlyList<WwisePickerItem> items,
        string defaultCategory = null,
        bool allowClearToZero = true,
        bool allowCustomId = true)
    {
        InitializeComponent();
        Title = title;
        SelectedId = currentId;
        allItems = items ?? [];
        this.allowCustomId = allowCustomId;

        CurrentText.Text = currentId != 0 ? $"Current: {currentId} (0x{currentId:X8})" : "Current: None (0)";
        ClearZeroBtn.Visibility = allowClearToZero ? Visibility.Visible : Visibility.Collapsed;
        CustomIdCard.Visibility = allowCustomId ? Visibility.Visible : Visibility.Collapsed;

        if (allowCustomId && currentId != 0)
            CustomIdBox.Text = currentId.ToString(CultureInfo.InvariantCulture);

        // Build category filter options preserving insertion order of categories
        var catCounts = new List<(string Cat, int Count)>();
        var catIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in allItems)
        {
            string c = item.Category ?? "Other";
            if (!catIndex.TryGetValue(c, out int idx))
            {
                catIndex[c] = catCounts.Count;
                catCounts.Add((c, 1));
            }
            else
            {
                catCounts[idx] = (c, catCounts[idx].Count + 1);
            }
        }

        var catOptions = new List<CategoryOption> { new(null, $"All ({allItems.Count:N0})") };
        foreach (var (cat, count) in catCounts)
            catOptions.Add(new(cat, $"{cat} ({count:N0})"));

        CategoryCombo.ItemsSource = catOptions;

        // If the current ID lives in a specific category, start on that category; otherwise use defaultCategory (or All)
        string initialCategory = defaultCategory;
        if (currentId != 0)
        {
            var currentMatch = allItems.FirstOrDefault(i => i.Id == currentId);
            if (currentMatch != null)
                initialCategory = currentMatch.Category;
        }

        var selectedCat = initialCategory != null
            ? catOptions.FirstOrDefault(o => string.Equals(o.CategoryKey, initialCategory, StringComparison.Ordinal))
            : null;
        CategoryCombo.SelectedItem = selectedCat ?? catOptions[0];

        ApplyFilter();

        if (currentId != 0 && ObjectListBox.ItemsSource is IEnumerable<WwisePickerItem> shown)
        {
            var cur = shown.FirstOrDefault(i => i.Id == currentId);
            if (cur != null)
            {
                suppressingSelectionToCustomBox = true;
                ObjectListBox.SelectedItem = cur;
                ObjectListBox.ScrollIntoView(cur);
                suppressingSelectionToCustomBox = false;
            }
        }

        Loaded += (_, _) =>
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
        };
    }

    public static List<WwisePickerItem> FilterItems(IReadOnlyList<WwisePickerItem> source, string categoryKey, string searchText)
    {
        if (source == null || source.Count == 0) return [];
        string query = searchText?.Trim().ToLowerInvariant();
        string[] tokens = string.IsNullOrEmpty(query)
            ? []
            : query.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        var result = new List<WwisePickerItem>(Math.Min(source.Count, 256));
        foreach (var item in source)
        {
            if (categoryKey != null && !string.Equals(item.Category, categoryKey, StringComparison.Ordinal))
                continue;
            if (tokens.Length > 0)
            {
                bool allMatch = true;
                string key = item.SearchKey ?? "";
                for (int i = 0; i < tokens.Length; i++)
                {
                    if (!key.Contains(tokens[i], StringComparison.Ordinal))
                    {
                        allMatch = false;
                        break;
                    }
                }
                if (!allMatch) continue;
            }
            result.Add(item);
        }
        return result;
    }

    public static bool TryParseWwiseId(string text, out uint id)
    {
        id = 0;
        string s = text?.Trim();
        if (string.IsNullOrEmpty(s)) return false;
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out id);
        return uint.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out id);
    }

    private void ApplyFilter()
    {
        if (SearchPlaceholder != null)
            SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;

        string catKey = (CategoryCombo.SelectedItem as CategoryOption)?.CategoryKey;
        var filtered = FilterItems(allItems, catKey, SearchBox.Text);
        ObjectListBox.ItemsSource = filtered;
        CountText.Text = filtered.Count == allItems.Count
            ? $"{filtered.Count:N0} object{(filtered.Count == 1 ? "" : "s")}"
            : $"Showing {filtered.Count:N0} of {allItems.Count:N0} objects";
    }

    private void Filter_Changed(object sender, EventArgs e)
    {
        if (!IsInitialized) return;
        ApplyFilter();
    }

    private void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down && ObjectListBox.Items.Count > 0)
        {
            ObjectListBox.SelectedIndex = Math.Max(0, ObjectListBox.SelectedIndex);
            ObjectListBox.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            if (ObjectListBox.SelectedItem is WwisePickerItem sel)
            {
                AcceptId(sel.Id);
                e.Handled = true;
            }
            else if (ObjectListBox.Items.Count == 1 && ObjectListBox.Items[0] is WwisePickerItem only)
            {
                AcceptId(only.Id);
                e.Handled = true;
            }
            else if (allowCustomId && TryParseWwiseId(SearchBox.Text, out uint typedId))
            {
                AcceptId(typedId);
                e.Handled = true;
            }
        }
    }

    private void ObjectListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (suppressingSelectionToCustomBox || !allowCustomId) return;
        if (ObjectListBox.SelectedItem is WwisePickerItem item)
        {
            CustomIdBox.Text = item.Id.ToString(CultureInfo.InvariantCulture);
            CustomIdHintText.Text = $"Selected: {item.Name} ({item.IdDisplay})";
        }
    }

    private void ObjectListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ObjectListBox.SelectedItem is WwisePickerItem item)
            AcceptId(item.Id);
    }

    private void ObjectListBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && ObjectListBox.SelectedItem is WwisePickerItem item)
        {
            AcceptId(item.Id);
            e.Handled = true;
        }
    }

    private void CustomIdBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!allowCustomId) return;
        if (TryParseWwiseId(CustomIdBox.Text, out uint val))
        {
            UseCustomIdBtn.IsEnabled = true;
            CustomIdHintText.Text = $"Parsed ID: {val} (0x{val:X8})";
        }
        else
        {
            UseCustomIdBtn.IsEnabled = false;
            CustomIdHintText.Text = string.IsNullOrWhiteSpace(CustomIdBox.Text)
                ? ""
                : "Enter an unsigned decimal integer or 0xHex value.";
        }
    }

    private void CustomIdBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && TryParseWwiseId(CustomIdBox.Text, out uint val))
        {
            AcceptId(val);
            e.Handled = true;
        }
    }

    private void UseCustomId_Click(object sender, RoutedEventArgs e)
    {
        if (TryParseWwiseId(CustomIdBox.Text, out uint val))
            AcceptId(val);
    }

    private void HashNameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        string text = HashNameBox.Text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            HashApplyBtn.IsEnabled = false;
            CustomIdHintText.Text = "";
        }
        else
        {
            uint hash = WwiseHelper.GetId(text);
            HashApplyBtn.IsEnabled = true;
            CustomIdHintText.Text = $"FNV-1(\"{text}\") = {hash} (0x{hash:X8})";
        }
    }

    private void HashNameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplyHashedName();
            e.Handled = true;
        }
    }

    private void HashApply_Click(object sender, RoutedEventArgs e) => ApplyHashedName();

    private void ApplyHashedName()
    {
        string text = HashNameBox.Text?.Trim();
        if (string.IsNullOrEmpty(text)) return;
        uint hash = WwiseHelper.GetId(text);
        CustomIdBox.Text = hash.ToString(CultureInfo.InvariantCulture);
        CustomIdHintText.Text = $"Applied FNV-1(\"{text}\") = {hash} (0x{hash:X8})";
    }

    private void ClearZero_Click(object sender, RoutedEventArgs e) => AcceptId(0);

    private void Select_Click(object sender, RoutedEventArgs e)
    {
        if (ObjectListBox.SelectedItem is WwisePickerItem item)
        {
            AcceptId(item.Id);
            return;
        }
        if (allowCustomId && TryParseWwiseId(CustomIdBox.Text, out uint val))
        {
            AcceptId(val);
            return;
        }
        if (ObjectListBox.Items.Count == 1 && ObjectListBox.Items[0] is WwisePickerItem only)
        {
            AcceptId(only.Id);
        }
    }

    private void AcceptId(uint id)
    {
        SelectedId = id;
        DialogResult = true;
    }
}
