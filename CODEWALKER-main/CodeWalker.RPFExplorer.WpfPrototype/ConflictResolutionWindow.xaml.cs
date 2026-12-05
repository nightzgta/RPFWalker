using System.Windows;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class ConflictResolutionWindow : Window
    {
        public string Policy { get; private set; }

        public ConflictResolutionWindow(int conflicts, string destination)
        {
            InitializeComponent();
            DetailText.Text = "Совпадений: " + conflicts + "\nНазначение: " + destination + "\n\nВыберите правило для всей операции.";
        }

        private void Skip_Click(object sender, RoutedEventArgs e) { Policy = "skip"; DialogResult = true; }
        private void Replace_Click(object sender, RoutedEventArgs e) { Policy = "replace"; DialogResult = true; }
        private void Cancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; }
    }
}
