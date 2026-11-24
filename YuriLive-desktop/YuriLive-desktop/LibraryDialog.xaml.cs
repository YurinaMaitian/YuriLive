using System.Windows;
using System.Windows.Controls;

namespace YuriLive_desktop;

public partial class LibraryDialog : Window
{
    public string SelectedPath = "";
    private List<(string Name, string Path)> _all = new();

    public LibraryDialog(List<(string Name, string Path)> items)
    {
        InitializeComponent();
        _all = items;
        Refill("");
    }

    private void Refill(string filter)
    {
        List.Items.Clear();
        foreach (var (name, path) in _all)
        {
            if (filter.Length == 0 || name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                List.Items.Add(name);
        }
    }

    private void Filter_TextChanged(object sender, TextChangedEventArgs e) => Refill(Filter.Text.Trim());

    private void List_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        var i = List.SelectedIndex;
        if (i < 0) return;
        var filter = Filter.Text.Trim();
        var matches = _all.Where(x => filter.Length == 0 ||
                                      x.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
        if (i < matches.Count)
        {
            SelectedPath = matches[i].Path;
            DialogResult = true;
        }
    }
}