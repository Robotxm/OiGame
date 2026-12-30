// Data-only reference for the shipped x64 managed interop contract.
// No target assembly is loaded, no DllImport and no hardware access.
// Layout sizes describe the CLR marshaller, NOT proof of the native ABI.
// Deliberately use default packing; do NOT change to Pack=1.
using System;
using System.Runtime.InteropServices;

namespace OiGame.Lighting.Interop
{
    public enum RGB_Index : int { R = 0, G = 1, B = 2 }
    public enum iGameLEDCalcMode : int { None, DeviceCalc, EasyCalc, SpaceCalc, Win11Mode }
    public enum iGameLEDDeviceType : int { UnKnow, GCard, MBoard, DRAM, Audio, ControlBox, KeyBoard, USBLED, Count }
    public enum iGameEasyCalc_LEDType : int
    {
        None = -1, Sleep, Static, Breath, ColorCycle, Rainbow, Tune, Flicker,
        Lightning, StarryNight, ImmersiveGameplay, Music, MusicA, RazerConnect,
        StatusDisplay, MusicC, MusicD, NewStart, Pulse, Count
    }
    public enum iGameSpaceCalc_LEDType : int
    {
        None = -1, Sleep, SpatialColor, Breath, ColorCycle, Rainbow, Music,
        Music2, Ocean, Music3, Music4, Aurora, Meteor, Energy, Flame, NewStart, Pulse, Count
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct RGB { public byte R, G, B; }
    [StructLayout(LayoutKind.Sequential)]
    public struct RGB_Calibrate { public float R, G, B; }
    [StructLayout(LayoutKind.Sequential)]
    public struct iGame_Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    public struct iGameSpaceCalc_Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    public struct iGameEasyCalc_LEDParameter
    {
        public iGameEasyCalc_LEDType LEDType;
        public RGB Color;
        public float Brightness;
        public int Sensitivity, Speed, LEDCount, FPS, Direction;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct iGameSpaceCalc_LEDParameter
    {
        public int X_length, Y_length;
        public iGameSpaceCalc_LEDType LEDType;
        public RGB Color;
        public float Brightness;
        public int Speed, Sensitivity, FPS, Direction;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct iGameEasyCalc_StateRealityData
    {
        public int temperature_Reality, temperature_Min, temperature_Max;
        public RGB Color_Min, Color_Normal, Color_Max;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct iGameSpaceCalc_PointList
    {
        public int Length;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 100)] public iGameSpaceCalc_Point[] Points;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct iGameEasyCalc_RGBList
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 100)] public RGB[] RGBList;
        public int Count;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct iGameSpaceCalc_Line
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 100)] public RGB[] axis_Y;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct iGameSpaceCalc_RGBData
    {
        public int X_length, Y_length;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 100)] public iGameSpaceCalc_Line[] axis_X;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct iGameLEDChannel
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 128)] public byte[] Name;
        public int Length, MaxLength, ChannelIndex;
        [MarshalAs(UnmanagedType.I1)] public bool Enabled;
        public RGB_Index RGB_Index_0, RGB_Index_1, RGB_Index_2;
        public RGB_Calibrate Calibration;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 100)] public iGame_Point[] Points;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct iGameLEDDevice_Buffer
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 128)] public byte[] Name;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 128)] public byte[] DeviceID;
        public int DeviceType, DeviceIndex, DeviceFlag, BusIndex, ChannelCount;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public iGameLEDChannel[] Channel;
        public iGameLEDCalcMode LEDCalcMode;
        // These two fields have NO I1 annotation in the shipped managed declaration.
        public bool PMode, Win11Support;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct iGameTransfer_RGBData_ToApp
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 30002)] public byte[] Data;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct USBHIDDeviceBuffer
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 128)] public byte[] Device_Name;
        public int index, VID, PID;
    }

    // Allocation helpers for inline arrays. These are proposed replacement helpers,
    // not a reproduction of the original constructors or a hardware configuration.
    public static class Allocate
    {
        public static iGameLEDDevice_Buffer DeviceBuffer()
        {
            var d = new iGameLEDDevice_Buffer();
            d.Name = new byte[128]; d.DeviceID = new byte[128];
            d.Channel = new iGameLEDChannel[16];
            for (int c = 0; c < 16; c++)
            {
                d.Channel[c].Name = new byte[128];
                d.Channel[c].Points = new iGame_Point[100];
            }
            return d;
        }
        public static iGameSpaceCalc_RGBData SpaceFrame()
        {
            var d = new iGameSpaceCalc_RGBData();
            d.X_length = 100; d.Y_length = 100;
            d.axis_X = new iGameSpaceCalc_Line[100];
            for (int x = 0; x < 100; x++) d.axis_X[x].axis_Y = new RGB[100];
            return d;
        }
    }
}

