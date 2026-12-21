using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CoreFan.Services;

public static class VideoThumbnailService
{
    private const uint MF_SOURCE_READER_FIRST_VIDEO_STREAM = 0xFFFFFFFC;
    private const uint MF_SOURCE_READER_MEDIASOURCE = 0xFFFFFFFF;

    private static Guid MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING = new("fb394f3d-ccf1-42ee-bbb3-f9b845d5681d");
    private static Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static Guid MFMediaType_Video = new("73646976-0000-0010-8000-00aa00389b71");
    private static Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static Guid MFVideoFormat_RGB32 = new("00000016-0000-0010-8000-00aa00389b71");
    private static Guid MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static Guid MF_PD_DURATION = new("6c990d33-bb8e-477a-8598-0d5d96fcd88a");

    private sealed record CachedEntry(DateTime WriteUtc, long Length, BitmapSource Image, TimeSpan? Duration);
    private static readonly ConcurrentDictionary<string, CachedEntry> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object ExtractLock = new();

    public static List<FileInfo> GetRecentMp4Files(string directory, string? excludeActiveFile, int maxCount = 5)
    {
        var results = new List<FileInfo>();
        try
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                return results;

            var dirInfo = new DirectoryInfo(directory);
            bool isDriveRoot = dirInfo.Parent is null;

            foreach (var fi in dirInfo.EnumerateFiles("*.mp4", SearchOption.TopDirectoryOnly))
            {
                if (!string.IsNullOrWhiteSpace(excludeActiveFile) &&
                    fi.FullName.Equals(excludeActiveFile, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (fi.Length > 512)
                    results.Add(fi);
            }

            // If pointing to a dedicated folder (not a drive root like D:\), also include 1-level game subfolders (e.g. D:\视频录制\Apex Legends\*.mp4)
            if (!isDriveRoot)
            {
                foreach (var sub in dirInfo.EnumerateDirectories())
                {
                    if ((sub.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                        continue;
                    try
                    {
                        foreach (var fi in sub.EnumerateFiles("*.mp4", SearchOption.TopDirectoryOnly))
                        {
                            if (!string.IsNullOrWhiteSpace(excludeActiveFile) &&
                                fi.FullName.Equals(excludeActiveFile, StringComparison.OrdinalIgnoreCase))
                                continue;
                            if (fi.Length > 512)
                                results.Add(fi);
                        }
                    }
                    catch { }
                }
            }
        }
        catch { }

        return results
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Take(maxCount)
            .ToList();
    }

    public static (BitmapSource? Thumbnail, TimeSpan? Duration) GetOrExtract(string filePath, DateTime writeUtc, long length)
    {
        if (Cache.TryGetValue(filePath, out var cached) &&
            cached.WriteUtc == writeUtc &&
            cached.Length == length)
        {
            return (cached.Image, cached.Duration);
        }

        lock (ExtractLock)
        {
            if (Cache.TryGetValue(filePath, out cached) &&
                cached.WriteUtc == writeUtc &&
                cached.Length == length)
            {
                return (cached.Image, cached.Duration);
            }

            var extracted = ExtractViaMediaFoundation(filePath);
            if (extracted.Thumbnail is not null)
            {
                if (Cache.Count > 40)
                    Cache.Clear();
                Cache[filePath] = new CachedEntry(writeUtc, length, extracted.Thumbnail, extracted.Duration);
            }
            return extracted;
        }
    }

    private static (BitmapSource? Thumbnail, TimeSpan? Duration) ExtractViaMediaFoundation(string filePath)
    {
        if (!File.Exists(filePath)) return (null, null);

        bool started = MFStartup(0x00020070, 0) >= 0;
        IMFSourceReader? reader = null;
        try
        {
            MFCreateAttributes(out var attrs, 1);
            attrs.SetUINT32(ref MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING, 1);

            if (MFCreateSourceReaderFromURL(filePath, attrs, out reader) != 0 || reader is null)
                return (null, null);

            TimeSpan? duration = TryReadDuration(reader);

            MFCreateMediaType(out var rgbType);
            rgbType.SetGUID(ref MF_MT_MAJOR_TYPE, ref MFMediaType_Video);
            rgbType.SetGUID(ref MF_MT_SUBTYPE, ref MFVideoFormat_RGB32);

            if (reader.SetCurrentMediaType(MF_SOURCE_READER_FIRST_VIDEO_STREAM, IntPtr.Zero, rgbType) != 0)
                return (null, duration);

            if (reader.GetCurrentMediaType(MF_SOURCE_READER_FIRST_VIDEO_STREAM, out var curType) != 0 || curType is null)
                return (null, duration);

            curType.GetUINT64(ref MF_MT_FRAME_SIZE, out ulong frameSz);
            int w = (int)(frameSz >> 32);
            int h = (int)(frameSz & 0xFFFFFFFF);
            if (w <= 0 || h <= 0) return (null, duration);

            // Decode the initial IDR keyframe directly (instant 1-frame decode, 100% safe for short/static VFR clips)
            BitmapSource? thumb = null;
            for (int tries = 0; tries < 15; tries++)
            {
                if (reader.ReadSample(MF_SOURCE_READER_FIRST_VIDEO_STREAM, 0, out _, out uint flags, out _, out var smp) != 0)
                    break;

                if (smp is not null)
                {
                    if (reader.GetCurrentMediaType(MF_SOURCE_READER_FIRST_VIDEO_STREAM, out var actualType) == 0 && actualType is not null)
                    {
                        actualType.GetUINT64(ref MF_MT_FRAME_SIZE, out ulong actualSz);
                        int aw = (int)(actualSz >> 32);
                        int ah = (int)(actualSz & 0xFFFFFFFF);
                        if (aw > 0 && ah > 0) { w = aw; h = ah; }
                    }
                    smp.ConvertToContiguousBuffer(out var buf);
                    buf.Lock(out IntPtr ptr, out _, out uint len);
                    try
                    {
                        int stride = w * 4;
                        if (len >= (uint)(stride * h))
                        {
                            var full = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, ptr, stride * h, stride);
                            full.Freeze();
                            double scale = 480.0 / Math.Max(1, w);
                            var scaled = new TransformedBitmap(full, new ScaleTransform(scale, scale));
                            scaled.Freeze();
                            int tw = scaled.PixelWidth;
                            int th = scaled.PixelHeight;
                            int tStride = tw * 4;
                            byte[] pixels = new byte[tStride * th];
                            scaled.CopyPixels(pixels, tStride, 0);
                            thumb = BitmapSource.Create(tw, th, 96, 96, PixelFormats.Bgr32, null, pixels, tStride);
                            thumb.Freeze();
                        }
                    }
                    finally
                    {
                        buf.Unlock();
                        Marshal.ReleaseComObject(buf);
                        Marshal.ReleaseComObject(smp);
                    }
                    if (thumb is not null) break;
                }

                if ((flags & 2) != 0) break;
            }

            return (thumb, duration);
        }
        catch
        {
            return (null, null);
        }
        finally
        {
            if (reader is not null)
            {
                try { Marshal.ReleaseComObject(reader); } catch { }
            }
            if (started)
            {
                try { MFShutdown(); } catch { }
            }
        }
    }

    private static TimeSpan? TryReadDuration(IMFSourceReader reader)
    {
        var pv = new PROPVARIANT();
        try
        {
            if (reader.GetPresentationAttribute(MF_SOURCE_READER_MEDIASOURCE, ref MF_PD_DURATION, out pv) == 0 &&
                pv.vt == 21 && pv.uhVal > 0) // VT_UI8 = 21
            {
                return TimeSpan.FromTicks((long)pv.uhVal);
            }
        }
        catch { }
        finally
        {
            try { PropVariantClear(ref pv); } catch { }
        }
        return null;
    }

    private static void TrySeekHns(IMFSourceReader reader, long hnsPosition)
    {
        var pv = new PROPVARIANT { vt = 20, hVal = hnsPosition }; // VT_I8 = 20
        Guid empty = Guid.Empty;
        try { _ = reader.SetCurrentPosition(ref empty, ref pv); } catch { }
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PROPVARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public long hVal;
        [FieldOffset(8)] public ulong uhVal;
    }

    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PROPVARIANT pvar);
    [DllImport("mfplat.dll")] private static extern int MFStartup(int version, int dwFlags);
    [DllImport("mfplat.dll")] private static extern int MFShutdown();
    [DllImport("mfplat.dll")] private static extern int MFCreateAttributes(out IMFAttributes ppMFAttributes, uint cInitialSize);
    [DllImport("mfplat.dll")] private static extern int MFCreateMediaType(out IMFAttributes ppMFType);
    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)]
    private static extern int MFCreateSourceReaderFromURL(string pwszURL, IMFAttributes pAttributes, out IMFSourceReader? ppSourceReader);

    [ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFAttributes
    {
        int GetItem(ref Guid guidKey, IntPtr pValue); int GetItemType(ref Guid guidKey, out int pType); int CompareItem(ref Guid guidKey, IntPtr Value, out bool pbResult); int Compare(IntPtr pTheirs, int MatchType, out bool pbResult); int GetUINT32(ref Guid guidKey, out uint punValue); int GetUINT64(ref Guid guidKey, out ulong punValue); int GetDouble(ref Guid guidKey, out double pfValue); int GetGUID(ref Guid guidKey, out Guid pguidValue); int GetStringLength(ref Guid guidKey, out uint pcchLength); int GetString(ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, IntPtr pcchLength); int GetAllocatedString(ref Guid guidKey, IntPtr ppwszValue, out uint pcchLength); int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize); int GetBlob(ref Guid guidKey, byte[] pBuf, uint cbBufSize, IntPtr pcbBlobSize); int GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize); int GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv); int SetItem(ref Guid guidKey, IntPtr Value); int DeleteItem(ref Guid guidKey); int DeleteAllItems(); int SetUINT32(ref Guid guidKey, uint unValue); int SetUINT64(ref Guid guidKey, ulong unValue); int SetDouble(ref Guid guidKey, double fValue); int SetGUID(ref Guid guidKey, ref Guid guidValue); int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue); int SetBlob(ref Guid guidKey, byte[] pBuf, uint cbBufSize); int SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown); int LockStore(); int UnlockStore(); int GetCount(out uint pcItems); int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue); int CopyAllItems(IntPtr pDest);
    }

    [ComImport, Guid("045fa593-8799-42b8-bc8d-8968c6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaBuffer
    {
        int Lock(out IntPtr ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
        int Unlock();
    }

    [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSample
    {
        int a1();int a2();int a3();int a4();int a5();int a6();int a7();int a8();int a9();int a10();int a11();int a12();int a13();int a14();int a15();int a16();int a17();int a18();int a19();int a20();int a21();int a22();int a23();int a24();int a25();int a26();int a27();int a28();int a29();int a30();
        int s1();int s2();int s3();int s4();int s5();int s6();int s7();int s8();
        int ConvertToContiguousBuffer(out IMFMediaBuffer ppBuffer);
    }

    [ComImport, Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSourceReader
    {
        [PreserveSig] int GetStreamSelection(uint dwStreamIndex, out bool pfSelected);
        [PreserveSig] int SetStreamSelection(uint dwStreamIndex, bool fSelected);
        [PreserveSig] int GetNativeMediaType(uint dwStreamIndex, uint dwMediaTypeIndex, out IMFAttributes? ppMediaType);
        [PreserveSig] int GetCurrentMediaType(uint dwStreamIndex, out IMFAttributes? ppMediaType);
        [PreserveSig] int SetCurrentMediaType(uint dwStreamIndex, IntPtr pdwReserved, IMFAttributes pMediaType);
        [PreserveSig] int SetCurrentPosition(ref Guid guidTimeFormat, ref PROPVARIANT varPosition);
        [PreserveSig] int ReadSample(uint dwStreamIndex, uint dwControlFlags, out uint pdwActualStreamIndex, out uint pdwStreamFlags, out long pllTimestamp, out IMFSample? ppSample);
        [PreserveSig] int Flush(uint dwStreamIndex);
        [PreserveSig] int GetServiceForStream(uint dwStreamIndex, ref Guid guidService, ref Guid riid, out IntPtr ppvObject);
        [PreserveSig] int GetPresentationAttribute(uint dwStreamIndex, ref Guid guidAttribute, out PROPVARIANT pvarAttribute);
    }
}
