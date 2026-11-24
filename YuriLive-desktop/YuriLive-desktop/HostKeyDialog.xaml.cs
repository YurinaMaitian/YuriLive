using System.Windows;

namespace YuriLive_desktop;

public partial class HostKeyDialog : Window
{
    public string Key = "";

    public HostKeyDialog(string existing)
    {
        InitializeComponent();
        KeyBox.Password = existing;
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        Key = KeyBox.Password.Trim();
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}