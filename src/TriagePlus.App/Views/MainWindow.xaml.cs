using System.Windows;

namespace TriagePlus.App.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        DataContext = ViewModel;
    }

    internal MainViewModel ViewModel { get; } = new();
}
