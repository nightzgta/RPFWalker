using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace CodeWalker.RpfExplorer.WpfPrototype;

public partial class StudioCard : UserControl
{
    internal StudioAsset Asset { get; }
    private CancellationTokenSource request;
    private readonly Action<StudioCard> refresh;
    private bool syncing;

    internal StudioCard(StudioAsset asset, string kind, string symbol, bool saved, Action<StudioAsset> open,
        Action<StudioAsset> favorite, Action<StudioCard> refresh)
    {
        InitializeComponent();
        Asset = asset;
        this.refresh = refresh;
        Title.Text = asset.Title;
        Pack.Text = asset.File.Pack;
        PackIcon.Source = ExplorerIconCache.Get(asset.File.Pack.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase) ? "rpf" : "folder");
        Kind.Text = kind;
        NameLabel.Text = asset.File.Name;
        GenderChip.Visibility = asset.Gender.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Gender.Text = asset.Gender;
        Mode.Text = asset.Kind switch { StudioKind.Texture => "2D", StudioKind.Animation => "YCD", _ => "3D" };
        TypeIcon.Text = asset.Kind switch { StudioKind.Texture => "\uEB9F", StudioKind.Animation => "\uE714", _ => "\uF158" };
        Label.Text = asset.Kind switch { StudioKind.Archetype => "Архетип", StudioKind.Texture => "Текстура", StudioKind.Animation => "Клип", _ => "Расцветка" };
        Open.ToolTip = asset.File.FullPath;
        Open.Click += (_, _) => open(asset);
        Star.Click += (_, _) => favorite(asset);
        Favorite(saved);
        InfoButton.Click += (_, _) => open(asset);
        if (asset.Kind == StudioKind.Map && asset.HasPreview)
        {
            Variants.Visibility = Visibility.Collapsed;
            InfoButton.Visibility = Visibility.Visible;
            InfoButton.Content = "Открыть сцену";
            Count.Text = asset.File.SizeLabel;
            return;
        }
        if (asset.HasPreview)
        {
            ShowChoices(asset.Variants.Select(v => Path.GetFileNameWithoutExtension(v.LocalName)).ToArray());
            return;
        }
        Busy.Visibility = Variants.Visibility = Visibility.Collapsed;
        InfoButton.Visibility = FileSymbol.Visibility = Visibility.Visible;
        FileFormat.Text = asset.File.Format;
        Glyph.Text = symbol;
        Count.Text = asset.File.SizeLabel;
        Mode.Text = asset.File.Entry.Length == 0 ? "Диск" : "RPF";
        TypeIcon.Text = asset.File.Entry.Length == 0 ? "\uEDA2" : "\uE7B8";
    }

    internal static string[] Options(string[] names) => names.Select((n, i) => $"{i + 1:00} / {names.Length:00}  ·  {n}").ToArray();

    internal void Favorite(bool value)
    {
        StarIcon.Text = value ? "\uE735" : "\uE734";
        StarIcon.SetResourceReference(TextBlock.ForegroundProperty, value ? "GroupHeaderText" : "TextSecondary");
    }

    private void ShowChoices(string[] names)
    {
        if (Asset.Kind == StudioKind.Map)
        {
            Count.Text = names.FirstOrDefault() ?? Asset.File.SizeLabel;
            return;
        }
        syncing = true;
        bool dictionary = Asset.IsWorld || Asset.Kind is StudioKind.Texture or StudioKind.Animation;
        Choice.ItemsSource = names.Length > 0 ? Options(names) : new[] { dictionary ? "—" : "Без внешнего YTD" };
        Choice.SelectedIndex = Asset.Selection;
        Choice.ToolTip = Choice.SelectedItem;
        Choice.IsEnabled = names.Length > 1;
        Count.Text = names.Length == 0 ? Path.GetExtension(Asset.File.Name).TrimStart('.').ToUpperInvariant() :
            names.Length + (Asset.Kind == StudioKind.Archetype ? " арх." : Asset.Kind == StudioKind.Animation ? " клип." : Asset.Kind == StudioKind.Texture ? " текст." : " YTD");
        syncing = false;
    }

    internal void Cancel()
    {
        request?.Cancel();
        request?.Dispose();
        request = null;
    }

    internal CancellationToken Start()
    {
        Cancel();
        request = new();
        Picture.Source = null;
        Hint.Text = "";
        Busy.Visibility = Visibility.Visible;
        return request.Token;
    }

    internal void Complete(BitmapSource bitmap, string[] choices, string error = null)
    {
        Busy.Visibility = Visibility.Collapsed;
        Picture.Source = bitmap;
        ShowChoices(choices);
        Hint.Text = error == null ? "" : error.StartsWith("В YFT только") ? "Нет геометрии транспорта" : "Нет превью";
        if (Asset.Kind == StudioKind.Map)
        {
            InfoButton.Content = error == null ? "Открыть сцену" : "Сведения о слое";
            if (error != null) Hint.Text = error.StartsWith("Слой ") ? error.Split(" без ")[0] : "Нет геометрии";
        }
        Open.ToolTip = error == null ? Asset.File.FullPath : error + "\n" + Asset.File.FullPath;
    }

    private void Changed(object sender, SelectionChangedEventArgs e)
    {
        if (syncing || Choice.SelectedIndex < 0 || Asset.Selection == Choice.SelectedIndex) return;
        Asset.Selection = Choice.SelectedIndex;
        refresh(this);
    }
}
