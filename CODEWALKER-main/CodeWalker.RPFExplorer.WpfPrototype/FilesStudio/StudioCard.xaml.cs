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

    internal StudioCard(StudioAsset asset, string kind, bool saved, Action<StudioAsset> open,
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
        Label.Text = asset.Kind switch { StudioKind.Texture => "Текстура", StudioKind.Animation => "Клип", _ => "Расцветка" };
        Open.ToolTip = asset.File.FullPath;
        Open.Click += (_, _) => open(asset);
        if (asset.UseVehicleViewer)
        {
            Variants.Visibility = Visibility.Collapsed;
            VehicleActions.Visibility = Visibility.Visible;
            if (asset.Kind != StudioKind.Vehicle) OpenVehicle.Content = "Model Viewer  ↗";
            OpenVehicle.Click += (_, _) => open(asset);
            CopyVehiclePaths.Click += (_, _) =>
            {
                string paths = asset.File.FullPath + (asset.Texture == null ? "" : Environment.NewLine + asset.Texture.FullPath);
                try { Clipboard.SetText(paths); }
                catch (Exception error) { CopyVehiclePaths.ToolTip = error.Message; }
            };
        }
        Star.Click += (_, _) => favorite(asset);
        Favorite(saved);
        ShowChoices(asset.Variants.Select(v => Path.GetFileNameWithoutExtension(v.LocalName)).ToArray());
    }

    internal static string[] Options(string[] names) => names.Select((n, i) => $"{i + 1:00} / {names.Length:00}  ·  {n}").ToArray();

    internal void Favorite(bool value)
    {
        StarIcon.Text = value ? "\uE735" : "\uE734";
        StarIcon.SetResourceReference(TextBlock.ForegroundProperty, value ? "GroupHeaderText" : "TextSecondary");
    }

    private void ShowChoices(string[] names)
    {
        syncing = true;
        bool dictionary = Asset.Kind is StudioKind.Texture or StudioKind.Animation;
        Choice.ItemsSource = names.Length > 0 ? Options(names) : new[] { dictionary ? "—" : "Без внешнего YTD" };
        Choice.SelectedIndex = Asset.Selection;
        Choice.ToolTip = Choice.SelectedItem;
        Choice.IsEnabled = names.Length > 1;
        Count.Text = names.Length == 0 ? Path.GetExtension(Asset.File.Name).TrimStart('.').ToUpperInvariant() :
            names.Length + (Asset.Kind == StudioKind.Animation ? " клип." : Asset.Kind == StudioKind.Texture ? " текст." : " YTD");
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
        Hint.Text = error == null ? "" : "Нет превью";
        Open.ToolTip = error == null ? Asset.File.FullPath : error + "\n" + Asset.File.FullPath;
    }

    private void Changed(object sender, SelectionChangedEventArgs e)
    {
        if (syncing || Choice.SelectedIndex < 0 || Asset.Selection == Choice.SelectedIndex) return;
        Asset.Selection = Choice.SelectedIndex;
        refresh(this);
    }
}
