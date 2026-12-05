using System.Windows;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class PromptWindow : Window
    {
        public string Value => ValueBox.Text.Trim();

        public PromptWindow(string title, string prompt, string initialValue = "")
        {
            InitializeComponent();
            Title = title;
            PromptText.Text = prompt;
            ValueBox.Text = initialValue;
            ValueBox.SelectAll();
            Loaded += (_, __) => ValueBox.Focus();
        }

        private void Ok_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(Value)) return;
            DialogResult = true;
        }
    }
}
