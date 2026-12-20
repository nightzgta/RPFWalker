using System;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace CodeWalker.RpfExplorer.WpfPrototype;

public partial class FilesStudioWindow
{
    private readonly Stopwatch vehicleTime = new();
    private VehicleParts vehicle;
    private float spinAngle, opening, targetOpening;

    private void ClearParts()
    {
        Parts.Children.Clear();
        vehicle = null;
        vehicleTime.Reset();
        VehicleControls.Visibility = Visibility.Collapsed;
        spinAngle = opening = targetOpening = 0;
        Steer.Value = 0;
        SteerValue.Text = "0°";
        Spin.IsChecked = false;
        renderer?.ClearPartGroupTransforms();
    }

    private void ConfigureParts(StudioPreview.Preview result)
    {
        var scene = result.Scene.Scene;
        StudioPreview.ConfigureLighting(renderer, scene.IsVehicleFragment || detail.Kind == StudioKind.Vehicle, detail.Kind);
        if (scene.IsVehicleFragment)
        {
            vehicle = new VehicleParts(scene);
            bool wheels = VehicleParts.Wheels.Any(vehicle.Has);
            bool doors = VehicleParts.Doors.Any(vehicle.Has);
            WheelControls.Visibility = wheels ? Visibility.Visible : Visibility.Collapsed;
            DoorControls.Visibility = doors ? Visibility.Visible : Visibility.Collapsed;
            VehicleControls.Visibility = wheels || doors ? Visibility.Visible : Visibility.Collapsed;
            vehicleTime.Restart();
        }
        if (result.Parts == null) return;
        foreach (var slot in result.Parts.Slots)
        {
            bool optional = result.Parts.Slots.Length > 1;
            if (!optional && slot.Choices.Length == 1) continue;
            var names = slot.Choices.Select(p => p.Name).ToArray();
            if (names.Distinct().Count() != names.Length) names = StudioCard.Options(names);
            Parts.Children.Add(new TextBlock { Text = slot.Title, Style = (Style)FindResource("Caption") });
            var picker = new ComboBox
            {
                Height = 28, Padding = new(8,4,26,4),
                ItemsSource = optional ? names.Prepend("Скрыть").ToArray() : names,
                SelectedIndex = optional ? 1 : 0
            };
            picker.SelectionChanged += (_, _) =>
            {
                if (preview != result || picker.SelectedIndex < 0) return;
                slot.Selected = picker.SelectedIndex - (optional ? 1 : 0);
                var model = result.Parts.Compose();
                renderer.SetPreparedScene(NativeModelRenderer.PrepareScene(model), preserveCamera: optional);
                Stats.Text = $"Треугольники  {model.TriangleCount:N0}  ·  Кости  {model.Bones.Count:N0}";
                Loading.Text = model.Meshes.Count == 0 ? "Все части скрыты" : "";
            };
            Parts.Children.Add(picker);
        }
    }

    private void SteerChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (SteerValue != null) SteerValue.Text = $"{e.NewValue:0}°";
        vehicle?.ApplyVehicleWheelTransforms(renderer, (float)e.NewValue, spinAngle);
    }

    private void ToggleDoors(object sender, RoutedEventArgs e) => targetOpening = sender == OpenAll ? 1 : 0;

    private void TickVehicle()
    {
        if (vehicle == null) return;
        float dt = Math.Min(.1f, (float)vehicleTime.Elapsed.TotalSeconds);
        vehicleTime.Restart();
        if (Spin.IsChecked == true)
        {
            spinAngle = (spinAngle + dt * 5.4f) % MathF.Tau;
            vehicle.ApplyVehicleWheelTransforms(renderer, (float)Steer.Value, spinAngle);
        }
        if (opening == targetOpening) return;
        opening = Math.Clamp(opening + Math.Sign(targetOpening - opening) * dt * 2.5f, 0, 1);
        float eased = opening * opening * (3 - 2 * opening);
        foreach (var group in VehicleParts.Doors)
            if (vehicle.Has(group)) vehicle.ApplyDoorOrHoodTransform(renderer, group, eased);
    }
}
