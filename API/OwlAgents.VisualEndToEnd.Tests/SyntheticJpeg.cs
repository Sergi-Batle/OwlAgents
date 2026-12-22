using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;

namespace OwlAgents.VisualEndToEnd.Tests;

// Windows GDI+ codec only, offscreen in-memory bitmaps. No desktop/window/screen APIs.
// Unlike wave4's structural byte stub, these are encoded AND decoded JPEG pixels.
[SupportedOSPlatform("windows")]
internal static class SyntheticJpeg
{
    internal const int Width = 32, Height = 24;
    internal static readonly uint[] Colors = [0xffff1818, 0xff18ef18, 0xff1818ef, 0xffefef18];
    internal static byte[] Make(uint color, uint sequence)
    {
        var startup = new Startup { Version = 1 };
        Ok(GdiplusStartup(out var token, ref startup, IntPtr.Zero));
        IntPtr bitmap = IntPtr.Zero;
        IStream? stream = null;
        try
        {
            Ok(GdipCreateBitmapFromScan0(Width, Height, 0, 0x26200A, IntPtr.Zero, out bitmap));
            for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++) Ok(GdipBitmapSetPixel(bitmap, x, y, color));
            stream = SHCreateMemStream(null, 0);
            var jpegCodec = new Guid("557cf401-1a04-11d3-9a73-0000f81ef32e");
            Ok(GdipSaveImageToStream(bitmap, stream, ref jpegCodec, IntPtr.Zero));
            stream.Stat(out var stat, 1);
            var encoded = new byte[checked((int)stat.cbSize)];
            stream.Seek(0, 0, IntPtr.Zero);
            stream.Read(encoded, encoded.Length, IntPtr.Zero);
            var jpeg = StripMetadata(encoded); // Broker rejects APP/COM; do not weaken that gate.
            var frame = new byte[26 + jpeg.Length];
            frame[0] = 1; frame[1] = 1;
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2), Width);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4), Height);
            BinaryPrimitives.WriteSingleBigEndian(frame.AsSpan(6), 1);
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(10), sequence);
            BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(14), (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(22), (uint)jpeg.Length);
            jpeg.CopyTo(frame, 26);
            Validate(frame, color, sequence); // Encoder output must really decode before testing transport.
            return frame;
        }
        finally
        {
            if (bitmap != IntPtr.Zero) GdipDisposeImage(bitmap);
            if (stream is not null) Marshal.ReleaseComObject(stream);
            GdiplusShutdown(token);
        }
    }
    internal static void Validate(byte[] frame, uint color, uint sequence)
    {
        Check.Equal((byte)1, frame[0], "wire version");
        Check.Equal((ushort)Width, BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(2)), "wire width");
        Check.Equal((ushort)Height, BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(4)), "wire height");
        Check.Equal(sequence, BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(10)), "wire sequence");
        Check.Equal(frame.Length - 26, (int)BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(22)), "wire JPEG length");
        var jpeg = frame[26..];
        var startup = new Startup { Version = 1 };
        Ok(GdiplusStartup(out var token, ref startup, IntPtr.Zero));
        IntPtr bitmap = IntPtr.Zero;
        var stream = SHCreateMemStream(jpeg, (uint)jpeg.Length);
        try
        {
            Ok(GdipLoadImageFromStream(stream, out bitmap));
            Ok(GdipGetImageWidth(bitmap, out var width)); Ok(GdipGetImageHeight(bitmap, out var height));
            Check.Equal((uint)Width, width, "decoded JPEG width"); Check.Equal((uint)Height, height, "decoded JPEG height");
            // Every pixel, not just SOI/SOF/EOI. JPEG is lossy: RGB tolerance 12.
            for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++)
            {
                Ok(GdipBitmapGetPixel(bitmap, x, y, out var actual));
                foreach (var shift in new[] { 0, 8, 16 })
                    Check.That(Math.Abs((int)((actual >> shift) & 255) - (int)((color >> shift) & 255)) <= 12,
                        "decoded stream contains only its synthetic color marker");
            }
        }
        finally
        {
            if (bitmap != IntPtr.Zero) GdipDisposeImage(bitmap);
            Marshal.ReleaseComObject(stream); GdiplusShutdown(token);
        }
    }
    private static byte[] StripMetadata(byte[] input)
    {
        using var output = new MemoryStream();
        output.Write(input, 0, 2);
        var offset = 2;
        while (offset + 4 <= input.Length)
        {
            Check.Equal((byte)255, input[offset], "encoded JPEG marker");
            var marker = input[offset + 1];
            if (marker == 218) { output.Write(input, offset, input.Length - offset); return output.ToArray(); }
            var length = BinaryPrimitives.ReadUInt16BigEndian(input.AsSpan(offset + 2));
            Check.That(length >= 2 && offset + 2 + length <= input.Length, "encoded segment bounds");
            if (marker is not (>= 224 and <= 239 or 254)) output.Write(input, offset, length + 2);
            offset += length + 2;
        }
        throw new InvalidDataException("JPEG missing scan");
    }
    private static void Ok(int status) => Check.Equal(0, status, "GDI+ codec status");
    [StructLayout(LayoutKind.Sequential)]
    private struct Startup { internal uint Version; internal IntPtr Callback; internal int SuppressThread, SuppressCodecs; }
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdiplusStartup(out nuint token, ref Startup input, IntPtr output);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern void GdiplusShutdown(nuint token);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipCreateBitmapFromScan0(int width, int height, int stride, int format, IntPtr scan, out IntPtr bitmap);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipBitmapSetPixel(IntPtr bitmap, int x, int y, uint argb);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipBitmapGetPixel(IntPtr bitmap, int x, int y, out uint argb);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipSaveImageToStream(IntPtr image, IStream stream, ref Guid codec, IntPtr parameters);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipLoadImageFromStream(IStream stream, out IntPtr image);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipGetImageWidth(IntPtr image, out uint width);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipGetImageHeight(IntPtr image, out uint height);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipDisposeImage(IntPtr image);
    [DllImport("shlwapi.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Interface)] private static extern IStream SHCreateMemStream(byte[]? bytes, uint size);
}
