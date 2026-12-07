#nullable enable

// Copyright (c) Amer Koleci and Contributors.
// Licensed under the MIT License. See License.txt in this directory.

using System;
using Vortice.Direct3D11;

namespace CodeWalker.RpfExplorer.WpfPrototype.Rendering;

/// <summary>
/// Arguments used for Device related events.
/// </summary>
public class DrawingSurfaceEventArgs : EventArgs
{
    /// <summary>
    /// Initializes a new DrawingSurfaceEventArgs.
    /// </summary>
    /// <param name="device">The <see cref="ID3D11Device1"/> associated with the event.</param>
    /// <param name="context">The <see cref="ID3D11DeviceContext1"/> associated with the event.</param>
    public DrawingSurfaceEventArgs(ID3D11Device1 device, ID3D11DeviceContext1 context)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(context);

        Device = device;
        Context = context;
    }

    /// <summary>
    /// Gets the <see cref="ID3D11Device1"/>.
    /// </summary>
    public ID3D11Device1 Device { get; }

    /// <summary>
    /// Gets the <see cref="ID3D11DeviceContext1"/>.
    /// </summary>
    public ID3D11DeviceContext1 Context { get; }
}
