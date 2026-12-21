using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace CoreFan.Services;

/// <summary>
/// Real-time single-pass 1-Video (NVENC H.264 passthrough) + 3-Audio (AAC 192kbps 48kHz Stereo)
/// Fragmented MP4 muxer powered by Windows Media Foundation + NAudio WASAPI:
///   Audio Track 1: Mixed (System + Microphone) [Default playback track]
///   Audio Track 2: System / Game Audio only
///   Audio Track 3: Microphone only
/// Zero temporary video files, zero post-recording remux wait, zero video re-encoding.
/// </summary>
internal sealed class MultiTrackMp4Session : Stream
{
    private const int TargetSampleRate = 48000;
    private const int TargetChannels = 2;
    private const int ChunkFrames = 960; // 20ms @ 48kHz
    private const int ChunkFloats = ChunkFrames * TargetChannels;
    private const int ChunkPcmBytes = ChunkFloats * 2; // 16-bit stereo

    private static Guid MF_TRANSCODE_CONTAINERTYPE = new("150ff23f-4abc-478b-ac4f-e1916fba1cca");
    private static Guid MFTranscodeContainerType_MPEG4 = new("dc6cd05d-b9d0-40ef-bd35-fa622c1ab28a");
    private static Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static Guid MFMediaType_Video = new("73646976-0000-0010-8000-00aa00389b71");
    private static Guid MFMediaType_Audio = new("73647561-0000-0010-8000-00aa00389b71");
    private static Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00aa00389b71");
    private static Guid MFAudioFormat_AAC = new("00001610-0000-0010-8000-00aa00389b71");
    private static Guid MFAudioFormat_PCM = new("00000001-0000-0010-8000-00aa00389b71");
    private static Guid MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static Guid MF_MT_FRAME_RATE = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    private static Guid MF_MT_INTERLACE_MODE = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    private static Guid MF_MT_AVG_BITRATE = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    private static Guid MF_MT_MPEG_SEQUENCE_HEADER = new("3c036de7-3ad0-4c9e-9216-ee6d6ac21cb3");
    private static Guid MF_MT_AUDIO_BITS_PER_SAMPLE = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
    private static Guid MF_MT_AUDIO_SAMPLES_PER_SECOND = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
    private static Guid MF_MT_AUDIO_NUM_CHANNELS = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
    private static Guid MF_MT_AUDIO_AVG_BYTES_PER_SECOND = new("1aab75c8-cfef-451c-ab95-ac034b8e1731");
    private static Guid MF_MT_AUDIO_BLOCK_ALIGNMENT = new("322de230-9eeb-43bd-ab7a-ff412251541d");
    private static Guid MFSampleExtension_CleanPoint = new("9cdf01d8-a0f0-43ba-b077-eaa06cbd728a");

    private readonly string _outputPath;
    private readonly int _targetFps;
    private readonly int _videoBitrate;
    private readonly object _writerLock = new();
    private readonly ConcurrentQueue<byte[]> _writeQueue = new();
    private readonly AutoResetEvent _writeSignal = new(false);
    private Thread? _videoMuxThread;
    private volatile bool _acceptingVideoWrites = true;
    private readonly MemoryStream _parseBuffer = new(256 * 1024);
    private readonly byte[] _prefixCache = new byte[128 * 1024]; // Exact first 128 KB (covers ftyp + moov)
    private readonly List<(long Offset, byte[] Header16)> _boxHeaders = new(1024);
    private long _nextTopBoxOffset;
    private long _virtualPos;
    private long _virtualLen;

    // Dual WASAPI ring buffers (48kHz stereo float32)
    private readonly FloatRingBuffer _sysRing = new(TargetSampleRate * TargetChannels * 3);
    private readonly FloatRingBuffer _micRing = new(TargetSampleRate * TargetChannels * 3);
    private WasapiLoopbackCapture? _sysCapture;
    private WasapiCapture? _micCapture;
    private Thread? _audioPumpThread;
    private volatile bool _capturingAudio;
    private volatile bool _videoCaptureActive;
    private volatile bool _writerStarted;
    private readonly Stopwatch _audioClock = new();

    // Parsed fMP4 video metadata & fragment state
    private uint _timescale = 60000;
    private uint _videoWidth = 1920;
    private uint _videoHeight = 1080;
    private int _nalLengthSize = 4;
    private byte[] _spsPpsAnnexB = [];
    private uint _trexDefaultDur;
    private uint _trexDefaultSize;
    private uint _trexDefaultFlags;
    private List<TrunSample>? _pendingSamples;
    private ulong _runningDecodeUnits;
    private long? _firstVideoPtsHns;
    private long _lastVideoEndHns;

    // Media Foundation SinkWriter
    private bool _mfStarted;
    private IMFSinkWriter? _sinkWriter;
    private uint _videoStreamIndex;
    private readonly uint[] _audioStreamIndices = new uint[3];
    private bool _finalized;

    private readonly record struct TrunSample(uint Duration, uint Size, uint Flags, int CtsOffset);

    public MultiTrackMp4Session(string outputPath, int targetFps, int videoBitrate)
    {
        _outputPath = outputPath;
        _targetFps = Math.Max(1, targetFps);
        _videoBitrate = videoBitrate;

        int hr = MFStartup(0x00020070, 0);
        _mfStarted = hr >= 0;

        _videoMuxThread = new Thread(VideoMuxWorkerLoop)
        {
            IsBackground = true,
            Name = "CoreFan-3Track-VideoMux",
            Priority = ThreadPriority.AboveNormal
        };
        _videoMuxThread.Start();

        StartAudioCapture();
    }

    private void StartAudioCapture()
    {
        _capturingAudio = true;

        try
        {
            _sysCapture = new WasapiLoopbackCapture();
            var sysFmt = _sysCapture.WaveFormat;
            _sysCapture.DataAvailable += (_, e) =>
            {
                if (_capturingAudio && e.BytesRecorded > 0)
                    PushResampledToStereo48k(e.Buffer, e.BytesRecorded, sysFmt, _sysRing);
            };
            _sysCapture.StartRecording();
        }
        catch
        {
            _sysCapture = null;
        }

        try
        {
            _micCapture = new WasapiCapture();
            var micFmt = _micCapture.WaveFormat;
            _micCapture.DataAvailable += (_, e) =>
            {
                if (_capturingAudio && e.BytesRecorded > 0)
                    PushResampledToStereo48k(e.Buffer, e.BytesRecorded, micFmt, _micRing);
            };
            _micCapture.StartRecording();
        }
        catch
        {
            _micCapture = null;
        }

        _audioPumpThread = new Thread(AudioMasterClockLoop)
        {
            IsBackground = true,
            Name = "CoreFan-3Track-Audio",
            Priority = ThreadPriority.AboveNormal
        };
        _audioPumpThread.Start();
    }

    public void NotifyVideoCaptureStarted()
    {
        if (_videoCaptureActive) return;
        _sysRing.Clear();
        _micRing.Clear();
        _audioClock.Restart();
        _videoCaptureActive = true;
    }

    private void AudioMasterClockLoop()
    {
        float[] sysChunk = new float[ChunkFloats];
        float[] micChunk = new float[ChunkFloats];
        byte[] mixPcm = new byte[ChunkPcmBytes];
        byte[] sysPcm = new byte[ChunkPcmBytes];
        byte[] micPcm = new byte[ChunkPcmBytes];
        long emittedFrames = 0;

        while (_capturingAudio)
        {
            if (!_videoCaptureActive)
            {
                // Discard pre-roll audio while NVENC is still warming up before video frame 0
                _sysRing.Clear();
                _micRing.Clear();
                Thread.Sleep(4);
                continue;
            }

            if (!_writerStarted)
            {
                // Video capture is active! Keep buffering audio from video t=0 until moov initializes SinkWriter
                Thread.Sleep(4);
                continue;
            }

            double elapsedSec = _audioClock.Elapsed.TotalSeconds;
            long targetFrames = (long)(elapsedSec * TargetSampleRate);

            if (targetFrames - emittedFrames < ChunkFrames)
            {
                Thread.Sleep(5);
                continue;
            }

            while (_capturingAudio && targetFrames - emittedFrames >= ChunkFrames)
            {
                _sysRing.ReadOrPadSilence(sysChunk);
                _micRing.ReadOrPadSilence(micChunk);

                for (int i = 0; i < ChunkFloats; i++)
                {
                    float s = sysChunk[i];
                    float m = micChunk[i];
                    float mix = Math.Clamp(s + m, -1.0f, 1.0f);

                    WriteInt16Sample(mixPcm, i * 2, mix);
                    WriteInt16Sample(sysPcm, i * 2, Math.Clamp(s, -1.0f, 1.0f));
                    WriteInt16Sample(micPcm, i * 2, Math.Clamp(m, -1.0f, 1.0f));
                }

                long tsHns = emittedFrames * 10_000_000L / TargetSampleRate;
                long durHns = ChunkFrames * 10_000_000L / TargetSampleRate;

                lock (_writerLock)
                {
                    if (_sinkWriter is not null && !_finalized)
                    {
                        WriteMfSample(_sinkWriter, _audioStreamIndices[0], mixPcm, tsHns, durHns, cleanPoint: true);
                        WriteMfSample(_sinkWriter, _audioStreamIndices[1], sysPcm, tsHns, durHns, cleanPoint: true);
                        WriteMfSample(_sinkWriter, _audioStreamIndices[2], micPcm, tsHns, durHns, cleanPoint: true);
                    }
                }

                emittedFrames += ChunkFrames;
            }
        }
    }

    private static void WriteInt16Sample(byte[] dst, int byteOffset, float sample)
    {
        short pcm = (short)Math.Round(sample * 32767.0f);
        dst[byteOffset] = (byte)(pcm & 0xFF);
        dst[byteOffset + 1] = (byte)((pcm >> 8) & 0xFF);
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (count <= 0) return;

        // Mirror writes within first 128 KB into _prefixCache so Media Foundation can read & patch moov/mehd on Finalize
        if (_virtualPos < _prefixCache.Length)
        {
            int copyCount = (int)Math.Min(count, _prefixCache.Length - _virtualPos);
            Buffer.BlockCopy(buffer, offset, _prefixCache, (int)_virtualPos, copyCount);
        }

        // Enqueue newly streamed tail bytes without running nested Media Foundation calls on ScreenRecorderLib's MF work queue!
        if (_acceptingVideoWrites)
        {
            if (_virtualPos >= _virtualLen)
            {
                byte[] chunk = new byte[count];
                Buffer.BlockCopy(buffer, offset, chunk, 0, count);
                _writeQueue.Enqueue(chunk);
                _writeSignal.Set();
            }
            else if (_virtualPos + count > _virtualLen)
            {
                int overlap = (int)(_virtualLen - _virtualPos);
                int tailCount = count - overlap;
                byte[] chunk = new byte[tailCount];
                Buffer.BlockCopy(buffer, offset + overlap, chunk, 0, tailCount);
                _writeQueue.Enqueue(chunk);
                _writeSignal.Set();
            }
        }

        _virtualPos += count;
        if (_virtualPos > _virtualLen)
            _virtualLen = _virtualPos;
    }

    private void VideoMuxWorkerLoop()
    {
        while (_acceptingVideoWrites || !_writeQueue.IsEmpty)
        {
            if (!_writeQueue.TryDequeue(out var chunk))
            {
                _writeSignal.WaitOne(15);
                continue;
            }

            try
            {
                long writePos = _parseBuffer.Length;
                _parseBuffer.Position = writePos;
                _parseBuffer.Write(chunk, 0, chunk.Length);
                ProcessCompleteBoxes();
            }
            catch
            {
                // Ignore malformed trailing bytes on teardown
            }
        }
    }

    private void ProcessCompleteBoxes()
    {
        byte[] buf = _parseBuffer.GetBuffer();
        int totalLen = (int)_parseBuffer.Length;
        int pos = 0;

        while (pos + 8 <= totalLen)
        {
            uint size32 = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(pos, 4));
            if (size32 < 8)
            {
                // Corrupt box header; drop buffer safely
                pos = totalLen;
                break;
            }

            int boxSize = (int)size32;
            if (pos + boxSize > totalLen)
                break; // Wait for more bytes

            int hdrCopy = Math.Min(16, boxSize);
            byte[] hdr16 = new byte[hdrCopy];
            Buffer.BlockCopy(buf, pos, hdr16, 0, hdrCopy);
            _boxHeaders.Add((_nextTopBoxOffset, hdr16));
            _nextTopBoxOffset += boxSize;

            string type = Encoding.ASCII.GetString(buf, pos + 4, 4);
            var boxSpan = new ReadOnlySpan<byte>(buf, pos, boxSize);

            if (type == "moov")
            {
                ParseMoovAndStartWriter(boxSpan);
            }
            else if (type == "moof")
            {
                _pendingSamples = ParseMoof(boxSpan);
            }
            else if (type == "mdat" && _pendingSamples is not null)
            {
                ForwardMdatSamples(boxSpan.Slice(8), _pendingSamples);
                _pendingSamples = null;
            }

            pos += boxSize;
        }

        if (pos > 0)
        {
            int remaining = totalLen - pos;
            if (remaining > 0)
                Buffer.BlockCopy(buf, pos, buf, 0, remaining);
            _parseBuffer.SetLength(remaining);
        }
    }

    private void ParseMoovAndStartWriter(ReadOnlySpan<byte> moov)
    {
        ScanMoovChildren(moov.Slice(8));

        lock (_writerLock)
        {
            if (_sinkWriter is not null) return;

            MFCreateAttributes(out var attrs, 2);
            attrs.SetGUID(ref MF_TRANSCODE_CONTAINERTYPE, ref MFTranscodeContainerType_MPEG4);

            int hr = MFCreateSinkWriterFromURL(_outputPath, IntPtr.Zero, attrs, out var writer);
            if (hr < 0)
                Marshal.ThrowExceptionForHR(hr);
            if (writer is null)
                throw new InvalidOperationException("Failed to create Media Foundation SinkWriter.");

            // 1. Add Video Stream (Compressed H.264 Passthrough - zero re-encoding!)
            MFCreateMediaType(out var vType);
            vType.SetGUID(ref MF_MT_MAJOR_TYPE, ref MFMediaType_Video);
            vType.SetGUID(ref MF_MT_SUBTYPE, ref MFVideoFormat_H264);
            vType.SetUINT64(ref MF_MT_FRAME_SIZE, ((ulong)_videoWidth << 32) | _videoHeight);
            vType.SetUINT64(ref MF_MT_FRAME_RATE, ((ulong)_targetFps << 32) | 1);
            vType.SetUINT32(ref MF_MT_INTERLACE_MODE, 2);
            vType.SetUINT32(ref MF_MT_AVG_BITRATE, (uint)_videoBitrate);
            if (_spsPpsAnnexB.Length > 0)
                vType.SetBlob(ref MF_MT_MPEG_SEQUENCE_HEADER, _spsPpsAnnexB, (uint)_spsPpsAnnexB.Length);

            Marshal.ThrowExceptionForHR(writer.AddStream(vType, out _videoStreamIndex));
            Marshal.ThrowExceptionForHR(writer.SetInputMediaType(_videoStreamIndex, vType, IntPtr.Zero));

            // 2. Add 3 Audio Streams: Track 1 = 合音, Track 2 = 电脑声音, Track 3 = 麦克风
            for (int i = 0; i < 3; i++)
            {
                MFCreateMediaType(out var aOut);
                aOut.SetGUID(ref MF_MT_MAJOR_TYPE, ref MFMediaType_Audio);
                aOut.SetGUID(ref MF_MT_SUBTYPE, ref MFAudioFormat_AAC);
                aOut.SetUINT32(ref MF_MT_AUDIO_BITS_PER_SAMPLE, 16);
                aOut.SetUINT32(ref MF_MT_AUDIO_SAMPLES_PER_SECOND, TargetSampleRate);
                aOut.SetUINT32(ref MF_MT_AUDIO_NUM_CHANNELS, TargetChannels);
                aOut.SetUINT32(ref MF_MT_AUDIO_AVG_BYTES_PER_SECOND, 24000); // 192 kbps
                Marshal.ThrowExceptionForHR(writer.AddStream(aOut, out _audioStreamIndices[i]));

                MFCreateMediaType(out var aIn);
                aIn.SetGUID(ref MF_MT_MAJOR_TYPE, ref MFMediaType_Audio);
                aIn.SetGUID(ref MF_MT_SUBTYPE, ref MFAudioFormat_PCM);
                aIn.SetUINT32(ref MF_MT_AUDIO_BITS_PER_SAMPLE, 16);
                aIn.SetUINT32(ref MF_MT_AUDIO_SAMPLES_PER_SECOND, TargetSampleRate);
                aIn.SetUINT32(ref MF_MT_AUDIO_NUM_CHANNELS, TargetChannels);
                aIn.SetUINT32(ref MF_MT_AUDIO_BLOCK_ALIGNMENT, 4);
                aIn.SetUINT32(ref MF_MT_AUDIO_AVG_BYTES_PER_SECOND, TargetSampleRate * 4);
                Marshal.ThrowExceptionForHR(writer.SetInputMediaType(_audioStreamIndices[i], aIn, IntPtr.Zero));
            }

            Marshal.ThrowExceptionForHR(writer.BeginWriting());
            _sinkWriter = writer;
            if (!_videoCaptureActive)
                NotifyVideoCaptureStarted();
            _writerStarted = true;
        }
    }

    private void ScanMoovChildren(ReadOnlySpan<byte> span)
    {
        int p = 0;
        while (p + 8 <= span.Length)
        {
            int sz = (int)BinaryPrimitives.ReadUInt32BigEndian(span.Slice(p, 4));
            if (sz < 8 || p + sz > span.Length) break;
            string tp = Encoding.ASCII.GetString(span.Slice(p + 4, 4));
            var body = span.Slice(p + 8, sz - 8);

            if (tp is "trak" or "mdia" or "minf" or "stbl" or "mvex")
            {
                ScanMoovChildren(body);
            }
            else if (tp == "stsd" && body.Length > 8)
            {
                ScanMoovChildren(body.Slice(8));
            }
            else if (tp == "avc1" && body.Length >= 78)
            {
                _videoWidth = BinaryPrimitives.ReadUInt16BigEndian(body.Slice(24, 2));
                _videoHeight = BinaryPrimitives.ReadUInt16BigEndian(body.Slice(26, 2));
                ScanMoovChildren(body.Slice(78));
            }
            else if (tp == "avcC" && body.Length >= 7)
            {
                ParseAvcC(body);
            }
            else if (tp == "mdhd" && body.Length >= 16)
            {
                byte ver = body[0];
                _timescale = ver == 1 && body.Length >= 24
                    ? BinaryPrimitives.ReadUInt32BigEndian(body.Slice(20, 4))
                    : BinaryPrimitives.ReadUInt32BigEndian(body.Slice(12, 4));
                if (_timescale == 0) _timescale = 60000;
            }
            else if (tp == "trex" && body.Length >= 24)
            {
                _trexDefaultDur = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(12, 4));
                _trexDefaultSize = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(16, 4));
                _trexDefaultFlags = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(20, 4));
            }

            p += sz;
        }
    }

    private void ParseAvcC(ReadOnlySpan<byte> avcC)
    {
        _nalLengthSize = (avcC[4] & 0x03) + 1;
        int numSps = avcC[5] & 0x1F;
        int idx = 6;
        using var ms = new MemoryStream();
        ReadOnlySpan<byte> startCode = [0, 0, 0, 1];

        for (int i = 0; i < numSps && idx + 2 <= avcC.Length; i++)
        {
            int len = BinaryPrimitives.ReadUInt16BigEndian(avcC.Slice(idx, 2));
            idx += 2;
            if (idx + len > avcC.Length) break;
            ms.Write(startCode);
            ms.Write(avcC.Slice(idx, len));
            idx += len;
        }

        if (idx < avcC.Length)
        {
            int numPps = avcC[idx++];
            for (int i = 0; i < numPps && idx + 2 <= avcC.Length; i++)
            {
                int len = BinaryPrimitives.ReadUInt16BigEndian(avcC.Slice(idx, 2));
                idx += 2;
                if (idx + len > avcC.Length) break;
                ms.Write(startCode);
                ms.Write(avcC.Slice(idx, len));
                idx += len;
            }
        }

        _spsPpsAnnexB = ms.ToArray();
    }

    private List<TrunSample> ParseMoof(ReadOnlySpan<byte> moof)
    {
        var list = new List<TrunSample>();
        uint defDur = _trexDefaultDur;
        uint defSize = _trexDefaultSize;
        uint defFlags = _trexDefaultFlags;

        int p = 8;
        while (p + 8 <= moof.Length)
        {
            int sz = (int)BinaryPrimitives.ReadUInt32BigEndian(moof.Slice(p, 4));
            if (sz < 8 || p + sz > moof.Length) break;
            string tp = Encoding.ASCII.GetString(moof.Slice(p + 4, 4));
            if (tp == "traf")
            {
                var traf = moof.Slice(p + 8, sz - 8);
                int tpIdx = 0;
                while (tpIdx + 8 <= traf.Length)
                {
                    int csz = (int)BinaryPrimitives.ReadUInt32BigEndian(traf.Slice(tpIdx, 4));
                    if (csz < 8 || tpIdx + csz > traf.Length) break;
                    string ctp = Encoding.ASCII.GetString(traf.Slice(tpIdx + 4, 4));
                    var cbody = traf.Slice(tpIdx + 8, csz - 8);

                    if (ctp == "tfhd" && cbody.Length >= 8)
                    {
                        uint flags = BinaryPrimitives.ReadUInt32BigEndian(cbody.Slice(0, 4)) & 0xFFFFFF;
                        int o = 8; // skip version/flags(4) + track_ID(4)
                        if ((flags & 0x000001) != 0) o += 8; // base_data_offset
                        if ((flags & 0x000002) != 0) o += 4; // sample_description_index
                        if ((flags & 0x000008) != 0 && o + 4 <= cbody.Length) { defDur = BinaryPrimitives.ReadUInt32BigEndian(cbody.Slice(o, 4)); o += 4; }
                        if ((flags & 0x000010) != 0 && o + 4 <= cbody.Length) { defSize = BinaryPrimitives.ReadUInt32BigEndian(cbody.Slice(o, 4)); o += 4; }
                        if ((flags & 0x000020) != 0 && o + 4 <= cbody.Length) { defFlags = BinaryPrimitives.ReadUInt32BigEndian(cbody.Slice(o, 4)); o += 4; }
                    }
                    else if (ctp == "tfdt" && cbody.Length >= 8)
                    {
                        byte ver = cbody[0];
                        _runningDecodeUnits = ver == 1 && cbody.Length >= 12
                            ? BinaryPrimitives.ReadUInt64BigEndian(cbody.Slice(4, 8))
                            : BinaryPrimitives.ReadUInt32BigEndian(cbody.Slice(4, 4));
                    }
                    else if (ctp == "trun" && cbody.Length >= 8)
                    {
                        uint vf = BinaryPrimitives.ReadUInt32BigEndian(cbody.Slice(0, 4));
                        uint flags = vf & 0xFFFFFF;
                        uint sampleCount = BinaryPrimitives.ReadUInt32BigEndian(cbody.Slice(4, 4));
                        int o = 8;
                        if ((flags & 0x000001) != 0) o += 4; // data_offset
                        uint firstSampleFlags = defFlags;
                        bool hasFirstFlags = (flags & 0x000004) != 0;
                        if (hasFirstFlags && o + 4 <= cbody.Length)
                        {
                            firstSampleFlags = BinaryPrimitives.ReadUInt32BigEndian(cbody.Slice(o, 4));
                            o += 4;
                        }

                        for (uint i = 0; i < sampleCount; i++)
                        {
                            uint dur = defDur;
                            uint ssz = defSize;
                            uint sfl = (i == 0 && hasFirstFlags) ? firstSampleFlags : defFlags;
                            int cts = 0;

                            if ((flags & 0x000100) != 0 && o + 4 <= cbody.Length) { dur = BinaryPrimitives.ReadUInt32BigEndian(cbody.Slice(o, 4)); o += 4; }
                            if ((flags & 0x000200) != 0 && o + 4 <= cbody.Length) { ssz = BinaryPrimitives.ReadUInt32BigEndian(cbody.Slice(o, 4)); o += 4; }
                            if ((flags & 0x000400) != 0 && o + 4 <= cbody.Length) { sfl = BinaryPrimitives.ReadUInt32BigEndian(cbody.Slice(o, 4)); o += 4; }
                            if ((flags & 0x000800) != 0 && o + 4 <= cbody.Length) { cts = BinaryPrimitives.ReadInt32BigEndian(cbody.Slice(o, 4)); o += 4; }

                            list.Add(new TrunSample(dur, ssz, sfl, cts));
                        }
                    }

                    tpIdx += csz;
                }
            }
            p += sz;
        }
        return list;
    }

    private void ForwardMdatSamples(ReadOnlySpan<byte> mdatPayload, List<TrunSample> samples)
    {
        if (_sinkWriter is null || _finalized) return;

        int offset = 0;
        foreach (var s in samples)
        {
            int sz = (int)s.Size;
            if (sz <= 0 || offset + sz > mdatPayload.Length) break;

            var frameAvcc = mdatPayload.Slice(offset, sz);
            offset += sz;

            bool isKeyFrame = (s.Flags & 0x00010000) == 0;
            byte[] annexB = ConvertAvccToAnnexB(frameAvcc, isKeyFrame);

            long rawPtsHns = (long)Math.Round(((double)_runningDecodeUnits + s.CtsOffset) * 10_000_000.0 / _timescale);
            _firstVideoPtsHns ??= rawPtsHns;
            long ptsHns = Math.Max(0, rawPtsHns - _firstVideoPtsHns.Value);
            long durHns = s.Duration > 0
                ? (long)Math.Round(s.Duration * 10_000_000.0 / _timescale)
                : (10_000_000L / _targetFps);

            _runningDecodeUnits += s.Duration;
            _lastVideoEndHns = Math.Max(_lastVideoEndHns, ptsHns + durHns);

            if (annexB.Length == 0) continue;

            lock (_writerLock)
            {
                if (_sinkWriter is not null && !_finalized)
                    _ = WriteMfSample(_sinkWriter, _videoStreamIndex, annexB, ptsHns, durHns, isKeyFrame);
            }
        }
    }

    private byte[] ConvertAvccToAnnexB(ReadOnlySpan<byte> avccFrame, bool isKeyFrame)
    {
        int extra = (isKeyFrame && _spsPpsAnnexB.Length > 0) ? _spsPpsAnnexB.Length : 0;
        using var ms = new MemoryStream(avccFrame.Length + extra + 16);
        ReadOnlySpan<byte> startCode = [0, 0, 0, 1];

        if (extra > 0)
            ms.Write(_spsPpsAnnexB, 0, _spsPpsAnnexB.Length);

        int p = 0;
        while (p + _nalLengthSize <= avccFrame.Length)
        {
            int nalLen = _nalLengthSize switch
            {
                4 => (int)BinaryPrimitives.ReadUInt32BigEndian(avccFrame.Slice(p, 4)),
                2 => BinaryPrimitives.ReadUInt16BigEndian(avccFrame.Slice(p, 2)),
                1 => avccFrame[p],
                _ => (int)BinaryPrimitives.ReadUInt32BigEndian(avccFrame.Slice(p, 4))
            };
            p += _nalLengthSize;
            if (nalLen <= 0 || p + nalLen > avccFrame.Length) break;

            ms.Write(startCode);
            ms.Write(avccFrame.Slice(p, nalLen));
            p += nalLen;
        }

        return ms.ToArray();
    }

    private static int WriteMfSample(IMFSinkWriter writer, uint streamIdx, byte[] payload, long tsHns, long durHns, bool cleanPoint)
    {
        MFCreateMemoryBuffer((uint)payload.Length, out var mfBuf);
        mfBuf.Lock(out IntPtr dst, out _, out _);
        Marshal.Copy(payload, 0, dst, payload.Length);
        mfBuf.Unlock();
        mfBuf.SetCurrentLength((uint)payload.Length);

        MFCreateSample(out var sample);
        sample.AddBuffer(mfBuf);
        sample.SetSampleTime(tsHns);
        sample.SetSampleDuration(durHns);
        if (cleanPoint)
            sample.SetUINT32(ref MFSampleExtension_CleanPoint, 1);

        IntPtr pSample = Marshal.GetIUnknownForObject(sample);
        try
        {
            return writer.WriteSample(streamIdx, pSample);
        }
        finally
        {
            Marshal.Release(pSample);
            Marshal.ReleaseComObject(sample);
            Marshal.ReleaseComObject(mfBuf);
        }
    }

    public void StopAudioCapture()
    {
        _capturingAudio = false;
    }

    public void CompleteAndFinalize()
    {
        if (_finalized) return;

        // 1. Drain any remaining video fragments written before Recorder finished
        _acceptingVideoWrites = false;
        _writeSignal.Set();
        try { _videoMuxThread?.Join(2000); } catch { }

        // 2. Stop WASAPI audio capture & pump
        _capturingAudio = false;
        try { _sysCapture?.StopRecording(); } catch { }
        try { _micCapture?.StopRecording(); } catch { }
        try { _audioPumpThread?.Join(800); } catch { }

        _sysCapture?.Dispose();
        _sysCapture = null;
        _micCapture?.Dispose();
        _micCapture = null;

        lock (_writerLock)
        {
            if (_finalized) return;
            _finalized = true;

            if (_sinkWriter is not null)
            {
                try { _ = _sinkWriter.Finalize_(); } catch { }
                try { Marshal.ReleaseComObject(_sinkWriter); } catch { }
                _sinkWriter = null;
            }
        }

        if (_mfStarted)
        {
            try { MFShutdown(); } catch { }
            _mfStarted = false;
        }
    }

    protected override void Dispose(bool disposing)
    {
        CompleteAndFinalize();
        base.Dispose(disposing);
    }

    // ---- Lightweight WASAPI Float32 -> 48kHz Stereo Resampler & RingBuffer ----

    private static void PushResampledToStereo48k(byte[] raw, int bytesRecorded, WaveFormat fmt, FloatRingBuffer dest)
    {
        int channels = Math.Max(1, fmt.Channels);
        bool isFloat = fmt.Encoding == WaveFormatEncoding.IeeeFloat ||
                       (fmt is WaveFormatExtensible ext && ext.SubFormat == AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT);
        int bytesPerSample = fmt.BitsPerSample / 8;
        if (bytesPerSample <= 0) return;

        int frameSize = bytesPerSample * channels;
        int srcFrames = bytesRecorded / frameSize;
        if (srcFrames <= 0) return;

        // Decode source frames to stereo L/R
        float[] srcStereo = new float[srcFrames * 2];
        for (int f = 0; f < srcFrames; f++)
        {
            int baseByte = f * frameSize;
            float left = ReadSampleAsFloat(raw, baseByte, bytesPerSample, isFloat);
            float right = channels >= 2
                ? ReadSampleAsFloat(raw, baseByte + bytesPerSample, bytesPerSample, isFloat)
                : left;
            srcStereo[f * 2] = left;
            srcStereo[f * 2 + 1] = right;
        }

        if (fmt.SampleRate == TargetSampleRate)
        {
            dest.Write(srcStereo, srcStereo.Length);
            return;
        }

        int dstFrames = Math.Max(1, (int)Math.Round((double)srcFrames * TargetSampleRate / fmt.SampleRate));
        float[] dstStereo = new float[dstFrames * 2];
        double ratio = (double)(srcFrames - 1) / Math.Max(1, dstFrames - 1);

        for (int i = 0; i < dstFrames; i++)
        {
            double srcPos = i * ratio;
            int idx0 = Math.Clamp((int)srcPos, 0, srcFrames - 1);
            int idx1 = Math.Min(idx0 + 1, srcFrames - 1);
            float frac = (float)(srcPos - idx0);

            dstStereo[i * 2] = srcStereo[idx0 * 2] + frac * (srcStereo[idx1 * 2] - srcStereo[idx0 * 2]);
            dstStereo[i * 2 + 1] = srcStereo[idx0 * 2 + 1] + frac * (srcStereo[idx1 * 2 + 1] - srcStereo[idx0 * 2 + 1]);
        }

        dest.Write(dstStereo, dstStereo.Length);
    }

    private static float ReadSampleAsFloat(byte[] buf, int offset, int bytesPerSample, bool isFloat)
    {
        if (isFloat && bytesPerSample == 4)
            return BitConverter.ToSingle(buf, offset);
        if (bytesPerSample == 2)
            return BitConverter.ToInt16(buf, offset) / 32768.0f;
        if (bytesPerSample == 4)
            return BitConverter.ToInt32(buf, offset) / 2147483648.0f;
        if (bytesPerSample == 3)
        {
            int v = (buf[offset + 2] << 24) | (buf[offset + 1] << 16) | (buf[offset] << 8);
            return (v >> 8) / 8388608.0f;
        }
        return 0f;
    }

    private static class AudioMediaSubtypes
    {
        public static readonly Guid MEDIASUBTYPE_IEEE_FLOAT = new("00000003-0000-0010-8000-00aa00389b71");
    }

    private sealed class FloatRingBuffer
    {
        private readonly object _lock = new();
        private readonly float[] _buf;
        private int _head;
        private int _tail;
        private int _count;

        public FloatRingBuffer(int capacityFloats) => _buf = new float[capacityFloats];

        public void Clear()
        {
            lock (_lock) { _head = 0; _tail = 0; _count = 0; }
        }

        public void Write(float[] data, int count)
        {
            lock (_lock)
            {
                for (int i = 0; i < count; i++)
                {
                    _buf[_tail] = data[i];
                    _tail = (_tail + 1) % _buf.Length;
                    if (_count == _buf.Length)
                        _head = (_head + 1) % _buf.Length;
                    else
                        _count++;
                }
            }
        }

        public void ReadOrPadSilence(float[] dest)
        {
            lock (_lock)
            {
                int toRead = Math.Min(_count, dest.Length);
                for (int i = 0; i < toRead; i++)
                {
                    dest[i] = _buf[_head];
                    _head = (_head + 1) % _buf.Length;
                }
                _count -= toRead;

                for (int i = toRead; i < dest.Length; i++)
                    dest[i] = 0f;
            }
        }
    }

    // ---- Stream Boilerplate (Virtual Seekable Stream for Media Foundation ByteStream Finalize) ----
    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => true;
    public override long Length => _virtualLen;
    public override long Position
    {
        get => _virtualPos;
        set => _virtualPos = Math.Max(0, value);
    }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count)
    {
        int avail = (int)Math.Clamp(_virtualLen - _virtualPos, 0, count);
        if (avail <= 0) return 0;

        Array.Clear(buffer, offset, avail);

        // Serve exact bytes from first 128 KB (ftyp, uuid, pdin, moov)
        if (_virtualPos < _prefixCache.Length)
        {
            int prefixAvail = (int)Math.Min(avail, _prefixCache.Length - _virtualPos);
            Buffer.BlockCopy(_prefixCache, (int)_virtualPos, buffer, offset, prefixAvail);
        }

        // Overlay recorded top-level box headers [size + type +mfhd] for positions >= 128 KB so box walkers never read size=0
        long readStart = _virtualPos;
        long readEnd = _virtualPos + avail;
        foreach (var (boxOff, hdr) in _boxHeaders)
        {
            if (boxOff >= readEnd) break;
            long hdrEnd = boxOff + hdr.Length;
            if (hdrEnd <= readStart) continue;

            long ovStart = Math.Max(readStart, boxOff);
            long ovEnd = Math.Min(readEnd, hdrEnd);
            int copyLen = (int)(ovEnd - ovStart);
            Buffer.BlockCopy(hdr, (int)(ovStart - boxOff), buffer, offset + (int)(ovStart - readStart), copyLen);
        }

        _virtualPos += avail;
        return avail;
    }
    public override long Seek(long offset, SeekOrigin origin)
    {
        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _virtualPos + offset,
            SeekOrigin.End => _virtualLen + offset,
            _ => _virtualPos
        };
        _virtualPos = Math.Max(0, target);
        return _virtualPos;
    }
    public override void SetLength(long value) => _virtualLen = Math.Max(0, value);

    // ---- Media Foundation P/Invoke & COM Interfaces ----
    [DllImport("mfplat.dll")] private static extern int MFStartup(int version, int dwFlags);
    [DllImport("mfplat.dll")] private static extern int MFShutdown();
    [DllImport("mfplat.dll")] private static extern int MFCreateMediaType(out IMFAttributes ppMFType);
    [DllImport("mfplat.dll")] private static extern int MFCreateAttributes(out IMFAttributes ppMFAttributes, uint cInitialSize);
    [DllImport("mfplat.dll")] private static extern int MFCreateMemoryBuffer(uint cbMaxLength, out IMFMediaBuffer ppBuffer);
    [DllImport("mfplat.dll")] private static extern int MFCreateSample(out IMFSample ppIMFSample);
    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)]
    private static extern int MFCreateSinkWriterFromURL(string pwszOutputURL, IntPtr pByteStream, IMFAttributes pAttributes, out IMFSinkWriter ppSinkWriter);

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
        int GetCurrentLength(out uint pcbCurrentLength);
        int SetCurrentLength(uint cbCurrentLength);
        int GetMaxLength(out uint pcbMaxLength);
    }

    [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSample
    {
        int GetItem(ref Guid guidKey, IntPtr pValue); int GetItemType(ref Guid guidKey, out int pType); int CompareItem(ref Guid guidKey, IntPtr Value, out bool pbResult); int Compare(IntPtr pTheirs, int MatchType, out bool pbResult); int GetUINT32(ref Guid guidKey, out uint punValue); int GetUINT64(ref Guid guidKey, out ulong punValue); int GetDouble(ref Guid guidKey, out double pfValue); int GetGUID(ref Guid guidKey, out Guid pguidValue); int GetStringLength(ref Guid guidKey, out uint pcchLength); int GetString(ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, IntPtr pcchLength); int GetAllocatedString(ref Guid guidKey, IntPtr ppwszValue, out uint pcchLength); int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize); int GetBlob(ref Guid guidKey, byte[] pBuf, uint cbBufSize, IntPtr pcbBlobSize); int GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize); int GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv); int SetItem(ref Guid guidKey, IntPtr Value); int DeleteItem(ref Guid guidKey); int DeleteAllItems(); int SetUINT32(ref Guid guidKey, uint unValue); int SetUINT64(ref Guid guidKey, ulong unValue); int SetDouble(ref Guid guidKey, double fValue); int SetGUID(ref Guid guidKey, ref Guid guidValue); int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue); int SetBlob(ref Guid guidKey, byte[] pBuf, uint cbBufSize); int SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown); int LockStore(); int UnlockStore(); int GetCount(out uint pcItems); int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue); int CopyAllItems(IntPtr pDest);
        int GetSampleFlags(out uint pdwSampleFlags); int SetSampleFlags(uint dwSampleFlags); int GetSampleTime(out long phnsSampleTime); int SetSampleTime(long hnsSampleTime); int GetSampleDuration(out long phnsSampleDuration); int SetSampleDuration(long hnsSampleDuration); int GetBufferCount(out uint pdwBufferCount); int GetBufferByIndex(uint dwIndex, out IMFMediaBuffer ppBuffer); int ConvertToContiguousBuffer(out IMFMediaBuffer ppBuffer); int AddBuffer(IMFMediaBuffer pBuffer); int RemoveBufferByIndex(uint dwIndex); int RemoveAllBuffers(); int GetTotalLength(out uint pcbTotalLength); int CopyToBuffer(IMFMediaBuffer pBuffer);
    }

    [ComImport, Guid("3137f1cd-fe5e-4805-a5d8-fb477448cb3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSinkWriter
    {
        int AddStream(IMFAttributes pTargetMediaType, out uint pdwStreamIndex);
        int SetInputMediaType(uint dwStreamIndex, IMFAttributes? pInputMediaType, IntPtr pEncodingParameters);
        int BeginWriting();
        int WriteSample(uint dwStreamIndex, IntPtr pSample);
        int SendStreamTick(uint dwStreamIndex, long llTimestamp);
        int PlaceMarker(uint dwStreamIndex, IntPtr pvContext);
        int NotifyEndOfSegment(uint dwStreamIndex);
        int Flush(uint dwStreamIndex);
        int Finalize_();
        int GetServiceForStream(uint dwStreamIndex, ref Guid guidService, ref Guid riid, out IntPtr ppvObject);
        int GetStatistics(uint dwStreamIndex, IntPtr pStats);
    }
}
