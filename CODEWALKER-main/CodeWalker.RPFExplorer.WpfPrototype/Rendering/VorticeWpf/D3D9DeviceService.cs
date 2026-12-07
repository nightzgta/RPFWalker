#nullable enable

// Copyright (c) Amer Koleci and Contributors.
// Licensed under the MIT License. See License.txt in this directory.

using System;
using System.Windows.Interop;
using System.Windows.Threading;
using SharpGen.Runtime;
using Vortice.Direct3D9;
using static Vortice.Direct3D9.D3D9;

namespace CodeWalker.RpfExplorer.WpfPrototype.Rendering;

internal static class D3D9DeviceService
{
    [ThreadStatic] private static int _activeClients;
    [ThreadStatic] private static IDirect3D9Ex? _d3dContext;
    [ThreadStatic] private static IDirect3DDevice9Ex? _device;
    [ThreadStatic] private static HwndSource? _deviceWindow;
    [ThreadStatic] private static DispatcherTimer? _idleTimer;

    public static IDirect3DDevice9Ex? D3DDevice => _device!;

    public static void Start(Dispatcher dispatcher)
    {
        _idleTimer?.Stop();
        if (_activeClients == 0 && !CanReuseDevice())
        {
            ReleaseIdleDevice();
            try
            {
                // The device serves shared offscreen textures even after its first viewer closes.
                _deviceWindow = new HwndSource(new HwndSourceParameters("RPF Walker Direct3D9")
                {
                    Width = 1,
                    Height = 1,
                    WindowStyle = unchecked((int)0x80000000) // WS_POPUP, initially hidden.
                });
                _d3dContext = Direct3DCreate9Ex();
                PresentParameters presentParameters = new()
                {
                    Windowed = true,
                    SwapEffect = SwapEffect.Discard,
                    DeviceWindowHandle = _deviceWindow.Handle,
                    PresentationInterval = PresentInterval.Default
                };
                _device = _d3dContext.CreateDeviceEx(0, DeviceType.Hardware, IntPtr.Zero,
                    CreateFlags.HardwareVertexProcessing | CreateFlags.Multithreaded | CreateFlags.FpuPreserve,
                    presentParameters);
            }
            catch
            {
                ReleaseIdleDevice();
                throw;
            }
        }

        if (_idleTimer == null)
        {
            _idleTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromSeconds(2) };
            _idleTimer.Tick += (_, _) => ReleaseIdleDevice();
            dispatcher.ShutdownStarted += (_, _) => ReleaseIdleDevice();
        }
        _activeClients++;
    }

    private static bool CanReuseDevice()
    {
        if (_device == null || _deviceWindow == null) return false;
        try
        {
            _device.CheckDeviceState(_deviceWindow.Handle);
            return true;
        }
        catch (SharpGenException)
        {
            return false;
        }
    }

    public static void End()
    {
        _activeClients--;
        if (_activeClients < 0)
            throw new InvalidOperationException();

        if (_activeClients == 0)
        {
            if (_idleTimer!.Dispatcher.HasShutdownStarted) ReleaseIdleDevice();
            else _idleTimer.Start();
        }
    }

    private static void ReleaseIdleDevice()
    {
        _idleTimer?.Stop();
        if (_activeClients != 0) return;
        _device?.Dispose();
        _device = null;
        _d3dContext?.Dispose();
        _d3dContext = null;
        _deviceWindow?.Dispose();
        _deviceWindow = null;
    }
}
