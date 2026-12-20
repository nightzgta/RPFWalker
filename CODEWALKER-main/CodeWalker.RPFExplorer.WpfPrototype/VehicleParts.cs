using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace CodeWalker.RpfExplorer.WpfPrototype;

internal sealed class VehicleParts
{
    internal static readonly string[] Doors = ["door_dside_f", "door_pside_f", "door_dside_r", "door_pside_r", "bonnet", "boot"];
    internal static readonly string[] Wheels = ["wheel_lf", "wheel_rf", "wheel_lr", "wheel_rr"];
    private readonly Dictionary<string, Vector3> vehiclePartPivots = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool bootIsSideHinged;
    private readonly HashSet<string> groups = new(StringComparer.OrdinalIgnoreCase);

    internal bool Has(string group) => groups.Contains(group);

    internal VehicleParts(NativeModelScene scene)
    {
        foreach (var mesh in scene.Meshes)
        {
            if (!string.IsNullOrWhiteSpace(mesh.PartGroup) && !vehiclePartPivots.ContainsKey(mesh.PartGroup))
            {
                vehiclePartPivots[mesh.PartGroup] = mesh.PartPivot;
                groups.Add(mesh.PartGroup);
            }
        }
        foreach (var boneName in Doors.Concat(Wheels))
        {
            if (!vehiclePartPivots.ContainsKey(boneName) && scene.BonePivotsYUp.TryGetValue(boneName, out var bp))
            {
                vehiclePartPivots[boneName] = bp;
            }
        }

        // Detect side-hinged tailgate (e.g. G-Class / SUV swing gate) vs top-hinged liftgate
        bootIsSideHinged = false;
        if (vehiclePartPivots.TryGetValue("boot", out var bootPivot))
        {
            var bootMeshes = scene.Meshes.Where(m => string.Equals(m.PartGroup, "boot", StringComparison.OrdinalIgnoreCase) && m.Positions?.Length > 0).ToList();
            if (bootMeshes.Count > 0)
            {
                var avgX = bootMeshes.SelectMany(m => m.Positions).Average(p => p.X);
                bootIsSideHinged = MathF.Abs(avgX - bootPivot.X) > 0.25f || MathF.Abs(bootPivot.X) > 0.35f;
            }
        }
    }

    internal void ApplyDoorOrHoodTransform(NativeModelRenderer renderer, string group, float ratio)
    {
        if (renderer == null) return;
        if (ratio <= 0.0001f)
        {
            renderer.SetPartGroupTransform(group, Matrix4x4.Identity);
            return;
        }

        if (!vehiclePartPivots.TryGetValue(group, out var pivot)) return;

        Matrix4x4 rot;
        switch (group.ToLowerInvariant())
        {
            case "door_dside_f":
            case "door_dside_r":
                rot = Matrix4x4.CreateRotationY(-1.18f * ratio);
                break;
            case "door_pside_f":
            case "door_pside_r":
                rot = Matrix4x4.CreateRotationY(1.18f * ratio);
                break;
            case "bonnet":
                rot = Matrix4x4.CreateRotationX(0.91f * ratio);
                break;
            case "boot":
                rot = bootIsSideHinged
                    ? Matrix4x4.CreateRotationY((pivot.X < 0f ? -1.42f : 1.42f) * ratio)
                    : Matrix4x4.CreateRotationX(-1.30f * ratio);
                break;
            default:
                return;
        }

        var mat = Matrix4x4.CreateTranslation(-pivot) * rot * Matrix4x4.CreateTranslation(pivot);
        renderer.SetPartGroupTransform(group, mat);
    }

    internal void ApplyVehicleWheelTransforms(NativeModelRenderer renderer, float wheelSteerDegrees, float wheelSpinRadians)
    {
        if (renderer == null) return;
        var steerRad = wheelSteerDegrees * MathF.PI / 180f;
        var spinRad = -wheelSpinRadians;
        foreach (var w in Wheels)
        {
            if (!vehiclePartPivots.TryGetValue(w, out var pivot)) continue;
            var isFront = w == "wheel_lf" || w == "wheel_rf";
            var localSteer = isFront ? steerRad : 0f;
            if (MathF.Abs(localSteer) < 0.0001f && MathF.Abs(spinRad) < 0.0001f)
            {
                renderer.SetPartGroupTransform(w, Matrix4x4.Identity);
                continue;
            }
            var mat = Matrix4x4.CreateTranslation(-pivot) *
                      Matrix4x4.CreateRotationX(spinRad) *
                      Matrix4x4.CreateRotationY(localSteer) *
                      Matrix4x4.CreateTranslation(pivot);
            renderer.SetPartGroupTransform(w, mat);
        }
    }
}
