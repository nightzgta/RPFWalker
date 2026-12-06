using System;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal readonly record struct ModelRenderCamera(int Width, int Height, float Zoom, float FovRadians, string Backdrop)
    {
        internal const float DefaultFovRadians = 0.56f;
        internal static readonly float DefaultHalfFovTangent = MathF.Tan(DefaultFovRadians / 2f);

        public (float Distance, float HalfFovTangent) GetLens(float distance, bool orthographic)
        {
            if (orthographic) return (distance, DefaultHalfFovTangent / Zoom);
            var halfFovTangent = MathF.Tan(FovRadians / 2f);
            // Hold the framing at the orbit target while the lens changes perspective.
            return (distance * DefaultHalfFovTangent / halfFovTangent, halfFovTangent / Zoom);
        }

        public (double X, double Y, double Width, double Height) FitFrame(double viewportWidth, double viewportHeight)
        {
            var scale = Math.Min(viewportWidth / Width, viewportHeight / Height);
            var width = Width * scale;
            var height = Height * scale;
            return ((viewportWidth - width) / 2, (viewportHeight - height) / 2, width, height);
        }
    }
}
