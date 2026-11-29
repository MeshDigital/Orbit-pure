using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace StemBenchmark;

/// <summary>One graphics adapter as DXGI enumerates it; <see cref="Index"/> is the DirectML device id.</summary>
public sealed record GpuAdapter(int Index, string Name, ulong DedicatedVideoMemory, bool IsSoftware);

/// <summary>
/// Lists the PC's graphics adapters in DXGI order — the order ONNX Runtime's DirectML provider numbers
/// its devices in. On laptops with an integrated and a discrete GPU, device 0 is often the integrated one
/// (a 2 GB Intel UHD next to an 8 GB RTX on the 2026-11-29 test laptop), so "device 0" is not "the GPU".
/// </summary>
public static class DxgiAdapters
{
    /// <summary>The adapters, or an empty list when DXGI isn't available (not Windows, or enumeration failed).</summary>
    public static IReadOnlyList<GpuAdapter> List()
    {
        var result = new List<GpuAdapter>();
        if (!OperatingSystem.IsWindows()) return result;
        try
        {
            var iid = typeof(IDXGIFactory1).GUID;
            if (CreateDXGIFactory1(ref iid, out var factory) < 0 || factory is null) return result;
            try
            {
                for (uint i = 0; i < 16; i++)
                {
                    if (factory.EnumAdapters1(i, out var adapter) < 0 || adapter is null) break; // DXGI_ERROR_NOT_FOUND ends the list
                    try
                    {
                        if (adapter.GetDesc1(out var desc) >= 0)
                            result.Add(new GpuAdapter((int)i, desc.Description.TrimEnd('\0'), (ulong)desc.DedicatedVideoMemory, (desc.Flags & 2) != 0));
                    }
                    finally { Marshal.ReleaseComObject(adapter); }
                }
            }
            finally { Marshal.ReleaseComObject(factory); }
        }
        catch (Exception ex) when (ex is COMException or DllNotFoundException or EntryPointNotFoundException or InvalidCastException)
        {
            Console.Error.WriteLine("Could not list graphics adapters: " + ex.Message);
        }
        return result;
    }

    /// <summary>The DirectML device to use: the hardware adapter with the most dedicated video memory (0 when unknown).</summary>
    public static int ChooseDirectMlDevice(IReadOnlyList<GpuAdapter> adapters)
    {
        GpuAdapter? best = null;
        foreach (var a in adapters)
            if (!a.IsSoftware && (best is null || a.DedicatedVideoMemory > best.DedicatedVideoMemory)) best = a;
        return best?.Index ?? 0;
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IDXGIFactory1? factory);

    // Vtable order matters; the methods ORBIT never calls are declared only to keep the slots aligned.
    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        void SetPrivateData();          // IDXGIObject
        void SetPrivateDataInterface();
        void GetPrivateData();
        void GetParent();
        void EnumAdapters();            // IDXGIFactory
        void MakeWindowAssociation();
        void GetWindowAssociation();
        void CreateSwapChain();
        void CreateSoftwareAdapter();
        [PreserveSig] int EnumAdapters1(uint index, [MarshalAs(UnmanagedType.Interface)] out IDXGIAdapter1? adapter); // IDXGIFactory1
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        void SetPrivateData();          // IDXGIObject
        void SetPrivateDataInterface();
        void GetPrivateData();
        void GetParent();
        void EnumOutputs();             // IDXGIAdapter
        void GetDesc();
        void CheckInterfaceSupport();
        [PreserveSig] int GetDesc1(out DxgiAdapterDesc1 desc); // IDXGIAdapter1
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiAdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public uint LuidLow;
        public int LuidHigh;
        public uint Flags;
    }
}
