// CodeWalker.RPFExplorer.WpfPrototype/NativeModelRenderer.AiBridge.cs
using CodeWalker.AI.Bridge;
using System;
using System.Numerics;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal sealed partial class NativeModelRenderer
    {
        internal BoundingBoxSnapshot GetAiBoundsSnapshot()
        {
            if (preparedScene != null)
            {
                var min = preparedScene.BoundsMin;
                var max = preparedScene.BoundsMax;
                var center = (min + max) * 0.5f;
                var dims = max - min;
                return new BoundingBoxSnapshot
                {
                    Min = new[] { min.X, min.Y, min.Z },
                    Max = new[] { max.X, max.Y, max.Z },
                    Center = new[] { center.X, center.Y, center.Z },
                    Dimensions = new[] { dims.X, dims.Y, dims.Z },
                    BoundingRadius = sceneBoundsRadius
                };
            }

            return new BoundingBoxSnapshot
            {
                Min = new[] { sceneBoundsCenter.X - sceneBoundsRadius, sceneBoundsCenter.Y - sceneBoundsRadius, sceneBoundsCenter.Z - sceneBoundsRadius },
                Max = new[] { sceneBoundsCenter.X + sceneBoundsRadius, sceneBoundsCenter.Y + sceneBoundsRadius, sceneBoundsCenter.Z + sceneBoundsRadius },
                Center = new[] { sceneBoundsCenter.X, sceneBoundsCenter.Y, sceneBoundsCenter.Z },
                Dimensions = new[] { sceneBoundsRadius * 2f, sceneBoundsRadius * 2f, sceneBoundsRadius * 2f },
                BoundingRadius = sceneBoundsRadius
            };
        }

        internal ViewerCameraStateSnapshot GetAiCameraSnapshot(string activeBackdrop)
        {
            var cosPitch = MathF.Cos(pitch);
            var eyeOffset = new Vector3(
                MathF.Sin(yaw) * cosPitch * distance,
                MathF.Sin(pitch) * distance,
                MathF.Cos(yaw) * cosPitch * distance);
            var eye = cameraTarget + eyeOffset;

            return new ViewerCameraStateSnapshot
            {
                YawRadians = yaw,
                PitchRadians = pitch,
                YawDegrees = yaw * 180f / MathF.PI,
                PitchDegrees = pitch * 180f / MathF.PI,
                Distance = distance,
                Target = new[] { cameraTarget.X, cameraTarget.Y, cameraTarget.Z },
                EyePosition = new[] { eye.X, eye.Y, eye.Z },
                IsOrthographic = orthographicView,
                AlignedViewAxis = alignedViewAxis,
                FovDegrees = (float)StudioFovDegrees,
                LightingMode = lightingMode ?? "Studio",
                BackdropMode = activeBackdrop ?? "graphite",
                Exposure = exposure,
                LightIntensity = lightIntensity,
                AmbientIntensity = ambientIntensity
            };
        }

        internal string CurrentActiveLod => activeLod ?? "High";
        internal bool CurrentShowBounds => showBounds;
    }
}
