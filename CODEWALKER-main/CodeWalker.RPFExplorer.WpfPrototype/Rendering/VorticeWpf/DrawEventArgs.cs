#nullable enable

// Copyright (c) Amer Koleci and Contributors.
// Licensed under the MIT License. See License.txt in this directory.

using System;
using Vortice.Direct3D11;

namespace CodeWalker.RpfExplorer.WpfPrototype.Rendering;

/// <summary>
/// Provides data for the Draw event.
/// </summary>
public class DrawEventArgs : DrawingSurfaceEventArgs
{
    public DrawEventArgs(DrawingSurface surface, ID3D11Device1 device, ID3D11DeviceContext1 context)
        : base(device, context)
    {
        ArgumentNullException.ThrowIfNull(surface);

        Surface = surface;
    }

    public DrawingSurface Surface { get; }

    public void InvalidateSurface()
    {
        Surface.Invalidate();
    }
}
