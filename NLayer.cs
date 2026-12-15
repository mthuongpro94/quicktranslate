/*
  NLayer - managed MP3 decoder (https://github.com/naudio/NLayer)
  Embedded as-is except for small C# 5 syntax ports (so csc.exe of .NET Framework can build it).

MIT License

Copyright (c) 2018 Mark Heath, Andrew Ward & Contributors

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
*/
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System;

// ---- Enums.cs ----
namespace NLayer
{
    public enum MpegVersion
    {
        Unknown = 0,
        Version1 = 10,
        Version2 = 20,
        Version25 = 25,
    }

    public enum MpegLayer
    {
        Unknown = 0,
        LayerI = 1,
        LayerII = 2,
        LayerIII = 3,
    }

    public enum MpegChannelMode
    {
        Stereo,
        JointStereo,
        DualChannel,
        Mono,
    }

    public enum StereoMode
    {
        Both,
        LeftOnly,
        RightOnly,
        DownmixToMono,
    }
}

// ---- IMpegFrame.cs ----
namespace NLayer
{
    /// <summary>
    /// Defines a standard way of representing a MPEG frame to the decoder
    /// </summary>
    public interface IMpegFrame
    {
        /// <summary>
        /// Sample rate of this frame
        /// </summary>
        int SampleRate { get; }

        /// <summary>
        /// The samplerate index (directly from the header)
        /// </summary>
        int SampleRateIndex { get; }

        /// <summary>
        /// Frame length in bytes
        /// </summary>
        int FrameLength { get; }

        /// <summary>
        /// Bit Rate
        /// </summary>
        int BitRate { get; }

        /// <summary>
        /// MPEG Version
        /// </summary>
        MpegVersion Version { get; }

        /// <summary>
        /// MPEG Layer
        /// </summary>
        MpegLayer Layer { get; }

        /// <summary>
        /// Channel Mode
        /// </summary>
        MpegChannelMode ChannelMode { get; }

        /// <summary>
        /// The number of samples in this frame
        /// </summary>
        int ChannelModeExtension { get; }

        /// <summary>
        /// The channel extension bits
        /// </summary>
        int SampleCount { get; }

        /// <summary>
        /// The bitrate index (directly from the header)
        /// </summary>
        int BitRateIndex { get; }

        /// <summary>
        /// Whether the Copyright bit is set
        /// </summary>
        bool IsCopyrighted { get; }

        /// <summary>
        /// Whether a CRC is present
        /// </summary>
        bool HasCrc { get; }

        /// <summary>
        /// Whether the CRC check failed (use error concealment strategy)
        /// </summary>
        bool IsCorrupted { get; }

        /// <summary>
        /// Resets the bit reader so frames can be reused
        /// </summary>
        void Reset();

        /// <summary>
        /// Provides sequential access to the bitstream in the frame (after the header and optional CRC)
        /// </summary>
        /// <param name="bitCount">The number of bits to read</param>
        /// <returns>-1 if the end of the frame has been encountered, otherwise the bits requested</returns>
        int ReadBits(int bitCount);
    }
}

// ---- MpegFile.cs ----
namespace NLayer
{
    public class MpegFile : IDisposable
    {
        System.IO.Stream _stream;
        bool _closeStream, _eofFound;

        Decoder.MpegStreamReader _reader;
        MpegFrameDecoder _decoder;

        object _seekLock = new object();
        long _position;
        int _encoderDelay, _encoderPadding;
        bool _decoderDelaySkipped;

        /// <summary>
        /// Construct Mpeg file representation from filename.
        /// </summary>
        /// <param name="fileName">The file which contains Mpeg data.</param>
        public MpegFile(string fileName)
        {
            Init(System.IO.File.Open(fileName, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.Read), true);
        }

        /// <summary>
        /// Construct Mpeg file representation from stream.
        /// </summary>
        /// <param name="stream">The input stream which contains Mpeg data.</param>
        public MpegFile(System.IO.Stream stream)
        {
            Init(stream, false);
        }

        void Init(System.IO.Stream stream, bool closeStream)
        {
            _stream = stream;
            _closeStream = closeStream;

            _reader = new Decoder.MpegStreamReader(_stream);

            _decoder = new MpegFrameDecoder();

            _encoderDelay = _reader.EncoderDelay;
            _encoderPadding = _reader.EncoderPadding;
        }

        /// <summary>
        /// Implements IDisposable.Dispose.
        /// </summary>
        public void Dispose()
        {
            if (_closeStream)
            {
                _stream.Dispose();
                _closeStream = false;
            }
        }
        /// <summary>
        /// Sample rate of source Mpeg, in Hertz.
        /// </summary>
        public int SampleRate { get { return _reader.SampleRate; } }

        /// <summary>
        /// Channel count of decoded output. This is the source channel count for
        /// <see cref="NLayer.StereoMode.Both"/>, but 1 for the single-channel modes
        /// (<see cref="NLayer.StereoMode.LeftOnly"/>, <see cref="NLayer.StereoMode.RightOnly"/>
        /// and <see cref="NLayer.StereoMode.DownmixToMono"/>).
        /// </summary>
        public int Channels { get { return OutputChannels; } }

        // The number of channels actually produced by ReadSamples, taking StereoMode into
        // account. All of the byte/sample/position math below is in terms of output channels.
        int OutputChannels { get { return StereoMode == StereoMode.Both ? _reader.Channels : 1; } }

        /// <summary>
        /// Whether the Mpeg stream supports seek operation.
        /// </summary>
        public bool CanSeek { get { return _reader.CanSeek; } }

        /// <summary>
        /// Data length of decoded data, in PCM.
        /// </summary>
        public long Length
        {
            get
            {
                var count = _reader.SampleCount;
                if (count < 0) return -1;
                return (count - _encoderDelay - _encoderPadding) * OutputChannels * sizeof(float);
            }
        }

        /// <summary>
        /// Media duration of the Mpeg file.
        /// </summary>
        public TimeSpan Duration
        {
            get
            {
                var len = _reader.SampleCount;
                if (len == -1) return TimeSpan.Zero;
                return TimeSpan.FromSeconds((double)(len - _encoderDelay - _encoderPadding) / _reader.SampleRate);
            }
        }

        /// <summary>
        /// Current decode position, in number of sample. Calling the setter will result in a seeking operation.
        /// </summary>
        public long Position
        {
            get { return _position; }
            set
            {
                if (!_reader.CanSeek) throw new InvalidOperationException("Cannot Seek!");
                if (value < 0L) throw new ArgumentOutOfRangeException("value");

                // we're thinking in 4-byte samples, pcmStep interleaved...  adjust accordingly
                var samples = value / sizeof(float) / OutputChannels;
                var sampleOffset = 0;

                // seek to the frame preceding the one we want (unless we're seeking to the first frame)
                if (samples >= _reader.FirstFrameSampleCount)
                {
                    sampleOffset = _reader.FirstFrameSampleCount;
                    samples -= sampleOffset;
                }

                lock (_seekLock)
                {
                    // seek the stream
                    var newPos = _reader.SeekTo(samples);
                    if (newPos == -1) throw new ArgumentOutOfRangeException("value");

                    _decoder.Reset();

                    // if we have a sample offset, decode the next frame
                    if (sampleOffset != 0)
                    {
                        _decoder.DecodeFrame(_reader.NextFrame(), _readBuf, 0); // throw away a frame (but allow the decoder to resync)
                        newPos += sampleOffset;
                    }

                    _position = newPos * sizeof(float) * OutputChannels;
                    _eofFound = false;
                    _decoderDelaySkipped = (newPos > 0 || _encoderDelay == 0);

                    // clear the decoder & buffer
                    _readBufOfs = _readBufLen = 0;
                }
            }
        }

        /// <summary>
        /// Current decode position, represented by time. Calling the setter will result in a seeking operation.
        /// </summary>
        public TimeSpan Time
        {
            get { return TimeSpan.FromSeconds((double)_position / sizeof(float) / OutputChannels / _reader.SampleRate); }
            set { Position = (long)(value.TotalSeconds * _reader.SampleRate * OutputChannels * sizeof(float)); }
        }

        /// <summary>
        /// Set the equalizer.
        /// </summary>
        /// <param name="eq">The equalizer, represented by an array of 32 adjustments in dB.</param>
        public void SetEQ(float[] eq)
        {
            _decoder.SetEQ(eq);
        }

        /// <summary>
        /// Stereo mode used in decoding.
        /// </summary>
        public StereoMode StereoMode
        {
            get { return _decoder.StereoMode; }
            set { _decoder.StereoMode = value; }
        }

        /// <summary>
        /// Read specified samples into provided buffer. Do exactly the same as <see cref="ReadSamples(float[], int, int)"/>
        /// except that the data is written in type of byte, while still representing single-precision float (in local endian).
        /// </summary>
        /// <param name="buffer">Buffer to write. Floating point data will be actually written into this byte array.</param>
        /// <param name="index">Writing offset on the destination buffer.</param>
        /// <param name="count">Length of samples to be read, in bytes.</param>
        /// <returns>Sample size actually reads, in bytes.</returns>
        public int ReadSamples(byte[] buffer, int index, int count)
        {
            if (index < 0 || index + count > buffer.Length) throw new ArgumentOutOfRangeException("index");

            // make sure we're asking for an even number of samples
            count -= (count % sizeof(float));

            return ReadSamplesImpl(buffer, index, count, 32);
        }

        /// <summary>
        /// Read specified samples into provided buffer, as PCM format.
        /// Result varies with diffirent <see cref="StereoMode"/>:
        /// <list type="bullet">
        /// <item>
        /// <description>For <see cref="NLayer.StereoMode.Both"/>, sample data on both two channels will occur in turn (left first).</description>
        /// </item>
        /// <item>
        /// <description>For <see cref="NLayer.StereoMode.LeftOnly"/> and <see cref="NLayer.StereoMode.RightOnly"/>, only data on
        /// specified channel will occur.</description>
        /// </item>
        /// <item>
        /// <description>For <see cref="NLayer.StereoMode.DownmixToMono"/>, two channels will be down-mixed into single channel.</description>
        /// </item>
        /// </list>
        /// </summary>
        /// <param name="buffer">Buffer to write.</param>
        /// <param name="index">Writing offset on the destination buffer.</param>
        /// <param name="count">Count of samples to be read.</param>
        /// <returns>Sample count actually reads.</returns>
        public int ReadSamples(float[] buffer, int index, int count)
        {
            if (index < 0 || index + count > buffer.Length) throw new ArgumentOutOfRangeException("index");

            // ReadSampleImpl "thinks" in bytes, so adjust accordingly
            return ReadSamplesImpl(buffer, index * sizeof(float), count * sizeof(float), 32) / sizeof(float);
        }

#if NET8_0_OR_GREATER
        /// <summary>
        /// Read samples into the provided span. Does exactly the same as
        /// <see cref="ReadSamples(Span{float})"/> except that the data is written as bytes,
        /// while still representing single-precision float (in local endian).
        /// </summary>
        /// <param name="buffer">Buffer to write. Floating point data will be actually written into this span.</param>
        /// <returns>Sample size actually read, in bytes.</returns>
        public int ReadSamples(Span<byte> buffer) => ReadSamplesImpl(buffer);

        /// <summary>
        /// Read samples into the provided span, as PCM format.
        /// Result varies with <see cref="StereoMode"/> exactly as for
        /// <see cref="ReadSamples(float[], int, int)"/>.
        /// </summary>
        /// <param name="buffer">Buffer to write.</param>
        /// <returns>Sample count actually read.</returns>
        public int ReadSamples(Span<float> buffer)
            => ReadSamplesImpl(MemoryMarshal.AsBytes(buffer)) / sizeof(float);
#endif

        public int ReadSamplesInt16(byte[] buffer, int index, int count)
        {
            if (index < 0 || index + count > buffer.Length * sizeof(short)) throw new ArgumentOutOfRangeException("index");

            return ReadSamplesImpl(buffer, index, count, 16) * sizeof(short) / sizeof(float);
        }

        public int ReadSamplesInt8(byte[] buffer, int index, int count)
        {
            if (index < 0 || index + count > buffer.Length * sizeof(float)) throw new ArgumentOutOfRangeException("index");

            return ReadSamplesImpl(buffer, index, count, 8) * sizeof(byte) / sizeof(float);
        }

        float[] _readBuf = new float[1152 * 2];
        int _readBufLen, _readBufOfs;

        // Total logical bytes of real audio (excludes encoder delay and end padding)
        long GetTotalBytes()
        {
            var rawSampleCount = _reader.SampleCount;
            return rawSampleCount >= 0 ? (rawSampleCount - _encoderDelay - _encoderPadding) * OutputChannels * sizeof(float) : long.MaxValue;
        }

        // Decode the next frame into _readBuf. Returns false once there is nothing
        // more to deliver. Caller must hold _seekLock.
        bool TryFillReadBuffer()
        {
            while (true)
            {
                if (_eofFound)
                {
                    return false;
                }

                var frame = _reader.NextFrame();
                if (frame == null)
                {
                    _eofFound = true;
                    return false;
                }

                try
                {
                    _readBufLen = _decoder.DecodeFrame(frame, _readBuf, 0) * sizeof(float);
                    _readBufOfs = 0;

                    // Skip encoder delay samples at the start of the stream
                    if (!_decoderDelaySkipped)
                    {
                        var skipBytes = _encoderDelay * OutputChannels * sizeof(float);
                        if (skipBytes > 0 && skipBytes <= _readBufLen)
                        {
                            _readBufOfs = skipBytes;
                        }
                        _decoderDelaySkipped = true;
                        // If delay exhausted the entire buffer, mark it empty so we refill next iteration
                        if (_readBufOfs >= _readBufLen)
                        {
                            _readBufLen = _readBufOfs = 0;
                        }
                    }
                }
                catch (System.IO.InvalidDataException)
                {
                    // bad frame...  try again...
                    _decoder.Reset();
                    _readBufOfs = _readBufLen = 0;
                    continue;
                }
                catch (System.IO.EndOfStreamException)
                {
                    // no more frames
                    _eofFound = true;
                    return false;
                }
                finally
                {
                    frame.ClearBuffer();
                }

                return true;
            }
        }

        // How many bytes of decoded audio can be handed out right now: whatever is
        // buffered, clamped to the request and to the logical end of the stream.
        // Returns 0 when the buffer is empty or the stream is spent.
        int AvailableBytes(long totalBytes, int count)
        {
            if (_readBufLen <= _readBufOfs) return 0;

            var temp = _readBufLen - _readBufOfs;
            if (temp > count) temp = count;

            // Don't deliver past the logical end. totalBytes is long.MaxValue when the
            // stream's length is unknown (a non-seekable source with no VBR header), so
            // stay in long arithmetic: truncating that subtraction to int wraps negative.
            var remaining = totalBytes - _position;
            if (temp > remaining) temp = (int)remaining;

            return temp;
        }

        // Book-keeping after `temp` bytes have been copied out of _readBuf.
        void AdvanceReadBuffer(int temp)
        {
            _position += temp;
            _readBufOfs += temp;

            // finally, mark the buffer as empty if we've read everything in it
            if (_readBufOfs == _readBufLen)
            {
                _readBufLen = 0;
            }
        }

        int ReadSamplesImpl(Array buffer, int index, int count, int bitDepth)
        {
            var cnt = 0;
            var totalBytes = GetTotalBytes();

            // lock around the entire read operation so seeking doesn't bork our buffers as we decode
            lock (_seekLock)
            {
                while (count > 0)
                {
                    // Trim end padding: stop once we've delivered all real audio
                    if (_position >= totalBytes)
                    {
                        _eofFound = true;
                        break;
                    }

                    var temp = AvailableBytes(totalBytes, count);
                    if (temp > 0)
                    {
                        if (bitDepth == 32)
                        {
                            Buffer.BlockCopy(_readBuf, _readBufOfs, buffer, index, temp);
                        }
                        else
                        {
                            // 8- and 16-bit output always targets a byte[] (the public
                            // ReadSamplesInt8/ReadSamplesInt16 overloads both take byte[]).
                            // Cast once and index directly; the previous Array.SetValue(object,...)
                            // calls boxed every byte written - one box per 8-bit sample, two per
                            // 16-bit sample. The arithmetic below is unchanged, so output is
                            // bit-for-bit identical.
                            var byteBuffer = (byte[])buffer;
                            var srcBase = _readBufOfs / sizeof(float);
                            var dstBase = index / sizeof(float);
                            var sampleCount = temp / sizeof(float);

                            if (bitDepth == 8)
                            {
                                for (int i = 0; i < sampleCount; i++)
                                {
                                    byteBuffer[dstBase + i] = (byte)Math.Round(127.5f * _readBuf[srcBase + i] + 127.5f);
                                }
                            }
                            else // bitDepth == 16
                            {
                                for (int i = 0; i < sampleCount; i++)
                                {
                                    var value = (int)Math.Round(32767.5f * _readBuf[srcBase + i] - 0.5f);
                                    if (value < 0)
                                    {
                                        value += 65536;
                                    }

                                    byteBuffer[2 * (dstBase + i)] = (byte)(value % 256);
                                    byteBuffer[2 * (dstBase + i) + 1] = (byte)(value / 256);
                                }
                            }
                        }

                        // now update our counters...
                        cnt += temp;

                        count -= temp;
                        index += temp;

                        AdvanceReadBuffer(temp);
                    }

                    // if the buffer is empty, try to fill it
                    //  NB: If we've already satisfied the read request, we'll still try to fill the buffer.
                    //      This ensures there's data in the pipe on the next call
                    if (_readBufLen == 0 && !TryFillReadBuffer())
                    {
                        break;
                    }
                }
            }
            return cnt;
        }

#if NET8_0_OR_GREATER
        int ReadSamplesImpl(Span<byte> buffer)
        {
            var cnt = 0;
            var totalBytes = GetTotalBytes();

            // make sure we're asking for an even number of samples
            var count = buffer.Length - (buffer.Length % sizeof(float));

            // lock around the entire read operation so seeking doesn't bork our buffers as we decode
            lock (_seekLock)
            {
                while (count > 0)
                {
                    // Trim end padding: stop once we've delivered all real audio
                    if (_position >= totalBytes)
                    {
                        _eofFound = true;
                        break;
                    }

                    var temp = AvailableBytes(totalBytes, count);
                    if (temp > 0)
                    {
                        MemoryMarshal.AsBytes(_readBuf.AsSpan()).Slice(_readBufOfs, temp).CopyTo(buffer.Slice(cnt));

                        // now update our counters...
                        cnt += temp;
                        count -= temp;

                        AdvanceReadBuffer(temp);
                    }

                    // if the buffer is empty, try to fill it
                    //  NB: If we've already satisfied the read request, we'll still try to fill the buffer.
                    //      This ensures there's data in the pipe on the next call
                    if (_readBufLen == 0 && !TryFillReadBuffer())
                    {
                        break;
                    }
                }
            }
            return cnt;
        }
#endif
    }
}

// ---- MpegFrameDecoder.cs ----
namespace NLayer
{
    public class MpegFrameDecoder
    {
        Decoder.LayerIDecoder _layerIDecoder;
        Decoder.LayerIIDecoder _layerIIDecoder;
        Decoder.LayerIIIDecoder _layerIIIDecoder;

        float[] _eqFactors;

        // channel buffers for getting data out of the decoders...
        // we do it this way so the stereo interleaving code is in one place: DecodeFrameImpl(...)
        // if we ever add support for multi-channel, we'll have to add a pass after the initial
        //  stereo decode (since multi-channel basically uses the stereo channels as a reference)
        float[] _ch0, _ch1;

        public MpegFrameDecoder()
        {
            _ch0 = new float[1152];
            _ch1 = new float[1152];
        }

        /// <summary>
        /// Set the equalizer.
        /// </summary>
        /// <param name="eq">The equalizer, represented by an array of 32 adjustments in dB.</param>
        public void SetEQ(float[] eq)
        {
            if (eq != null)
            {
                var factors = new float[32];
                for (int i = 0; i < eq.Length; i++)
                {
                    // convert from dB -> scaling
                    factors[i] = (float)Math.Pow(2, eq[i] / 6);
                }
                _eqFactors = factors;
            }
            else
            {
                _eqFactors = null;
            }
        }

        /// <summary>
        /// Stereo mode used in decoding.
        /// </summary>
        public StereoMode StereoMode { get; set; }

        /// <summary>
        /// Decode the Mpeg frame into provided buffer. Do exactly the same as <see cref="DecodeFrame(IMpegFrame, float[], int)"/>
        /// except that the data is written in type as byte array, while still representing single-precision float (in local endian).
        /// </summary>
        /// <param name="frame">The Mpeg frame to be decoded.</param>
        /// <param name="dest">Destination buffer. Decoded PCM (single-precision floating point array) will be written into it.</param>
        /// <param name="destOffset">Writing offset on the destination buffer.</param>
        /// <returns></returns>
        public int DecodeFrame(IMpegFrame frame, byte[] dest, int destOffset)
        {
            if (frame == null) throw new ArgumentNullException("frame");
            if (dest == null) throw new ArgumentNullException("dest");
            if (destOffset % 4 != 0) throw new ArgumentException("Must be an even multiple of 4", "destOffset");

            var bufferAvailable = (dest.Length - destOffset) / 4;
            if (bufferAvailable < RequiredSampleCount(frame))
            {
                throw new ArgumentException("Buffer not large enough!  Must be big enough to hold the frame's entire output.  This is up to 9,216 bytes.", "dest");
            }

            return DecodeFrameImpl(frame, dest, destOffset / 4) * 4;
        }

        /// <summary>
        /// Decode the Mpeg frame into provided buffer.
        /// Result varies with different <see cref="StereoMode"/>:
        /// <list type="bullet">
        /// <item>
        /// <description>For <see cref="NLayer.StereoMode.Both"/>, sample data on both two channels will occur in turn (left first).</description>
        /// </item>
        /// <item>
        /// <description>For <see cref="NLayer.StereoMode.LeftOnly"/> and <see cref="NLayer.StereoMode.RightOnly"/>, only data on
        /// specified channel will occur.</description>
        /// </item>
        /// <item>
        /// <description>For <see cref="NLayer.StereoMode.DownmixToMono"/>, two channels will be down-mixed into single channel.</description>
        /// </item>
        /// </list>
        /// </summary>
        /// <param name="frame">The Mpeg frame to be decoded.</param>
        /// <param name="dest">Destination buffer. Decoded PCM (single-precision floating point array) will be written into it.</param>
        /// <param name="destOffset">Writing offset on the destination buffer.</param>
        /// <returns></returns>
        public int DecodeFrame(IMpegFrame frame, float[] dest, int destOffset)
        {
            if (frame == null) throw new ArgumentNullException("frame");
            if (dest == null) throw new ArgumentNullException("dest");

            if (dest.Length - destOffset < RequiredSampleCount(frame))
            {
                throw new ArgumentException("Buffer not large enough!  Must be big enough to hold the frame's entire output.  This is up to 2,304 elements.", "dest");
            }

            return DecodeFrameImpl(frame, dest, destOffset);
        }

        // Decodes the frame into _ch0/_ch1 and returns the per-channel sample count
        // (0 if the frame's layer isn't supported). Shared by every output path so
        // they differ only in how the channel buffers are copied out.
        int DecodeToChannels(IMpegFrame frame)
        {
            frame.Reset();

            Decoder.LayerDecoderBase curDecoder = null;
            switch (frame.Layer)
            {
                case MpegLayer.LayerI:
                    if (_layerIDecoder == null)
                    {
                        _layerIDecoder = new Decoder.LayerIDecoder();
                    }
                    curDecoder = _layerIDecoder;
                    break;
                case MpegLayer.LayerII:
                    if (_layerIIDecoder == null)
                    {
                        _layerIIDecoder = new Decoder.LayerIIDecoder();
                    }
                    curDecoder = _layerIIDecoder;
                    break;
                case MpegLayer.LayerIII:
                    if (_layerIIIDecoder == null)
                    {
                        _layerIIIDecoder = new Decoder.LayerIIIDecoder();
                    }
                    curDecoder = _layerIIIDecoder;
                    break;
            }

            if (curDecoder == null) return 0;

            curDecoder.SetEQ(_eqFactors);
            curDecoder.StereoMode = StereoMode;

            return curDecoder.DecodeFrame(frame, _ch0, _ch1);
        }

        // True when the decoded output is a single channel: either the source is mono,
        // or the caller asked for one channel (LeftOnly / RightOnly / DownmixToMono).
        // In every one of those cases the layer decoder has already placed the single
        // channel of output in _ch0.
        bool IsSingleChannel(IMpegFrame frame)
        {
            return frame.ChannelMode == MpegChannelMode.Mono || StereoMode != StereoMode.Both;
        }

        int DecodeFrameImpl(IMpegFrame frame, Array dest, int destOffset)
        {
            var cnt = DecodeToChannels(frame);
            if (cnt > 0)
            {
                if (IsSingleChannel(frame))
                {
                    // Emit just that one channel rather than interleaving the (stale) _ch1.
                    Buffer.BlockCopy(_ch0, 0, dest, destOffset * sizeof(float), cnt * sizeof(float));
                }
                else if (dest is float[])
                {
                    float[] floatDest = (float[])dest;
                    // Full stereo into a float[] - the dominant path (MpegFile's internal
                    // buffer and the DecodeFrame(float[]) overload). Interleave by direct
                    // element assignment instead of a four-byte Buffer.BlockCopy per sample
                    // (which cost ~2,300 method calls per frame).
                    for (int i = 0; i < cnt; i++)
                    {
                        floatDest[destOffset++] = _ch0[i];
                        floatDest[destOffset++] = _ch1[i];
                    }
                    cnt *= 2;
                }
                else
                {
                    // Full stereo into a byte[] (the DecodeFrame(byte[]) overload): we don't
                    // have a float view of dest, so copy each sample's raw bytes.
                    for (int i = 0; i < cnt; i++)
                    {
                        Buffer.BlockCopy(_ch0, i * sizeof(float), dest, destOffset * sizeof(float), sizeof(float));
                        ++destOffset;
                        Buffer.BlockCopy(_ch1, i * sizeof(float), dest, destOffset * sizeof(float), sizeof(float));
                        ++destOffset;
                    }
                    cnt *= 2;
                }

                return cnt;
            }

            return 0;
        }

#if NET8_0_OR_GREATER
        /// <summary>
        /// Decode the Mpeg frame into the provided span. Does exactly the same as
        /// <see cref="DecodeFrame(IMpegFrame, Span{float})"/> except that the data is written as
        /// bytes, while still representing single-precision float (in local endian).
        /// </summary>
        /// <param name="frame">The Mpeg frame to be decoded.</param>
        /// <param name="dest">Destination span. Decoded PCM (single-precision floating point) will be written into it.</param>
        /// <returns>The number of bytes written.</returns>
        public int DecodeFrame(IMpegFrame frame, Span<byte> dest)
        {
            if (frame == null) throw new ArgumentNullException(nameof(frame));

            if (dest.Length / sizeof(float) < RequiredSampleCount(frame))
            {
                throw new ArgumentException("Buffer not large enough!  Must be big enough to hold the frame's entire output.  This is up to 9,216 bytes.", nameof(dest));
            }

            return DecodeFrameImpl(frame, MemoryMarshal.Cast<byte, float>(dest)) * sizeof(float);
        }

        /// <summary>
        /// Decode the Mpeg frame into the provided span.
        /// Result varies with <see cref="StereoMode"/> exactly as for
        /// <see cref="DecodeFrame(IMpegFrame, float[], int)"/>.
        /// </summary>
        /// <param name="frame">The Mpeg frame to be decoded.</param>
        /// <param name="dest">Destination span. Decoded PCM (single-precision floating point) will be written into it.</param>
        /// <returns>The number of samples written.</returns>
        public int DecodeFrame(IMpegFrame frame, Span<float> dest)
        {
            if (frame == null) throw new ArgumentNullException(nameof(frame));

            if (dest.Length < RequiredSampleCount(frame))
            {
                throw new ArgumentException("Buffer not large enough!  Must be big enough to hold the frame's entire output.  This is up to 2,304 elements.", nameof(dest));
            }

            return DecodeFrameImpl(frame, dest);
        }

        int DecodeFrameImpl(IMpegFrame frame, Span<float> dest)
        {
            var cnt = DecodeToChannels(frame);
            if (cnt == 0) return 0;

            if (IsSingleChannel(frame))
            {
                // Emit just that one channel rather than interleaving the (stale) _ch1.
                _ch0.AsSpan(0, cnt).CopyTo(dest);
                return cnt;
            }

            for (int i = 0, j = 0; i < cnt; i++)
            {
                dest[j++] = _ch0[i];
                dest[j++] = _ch1[i];
            }
            return cnt * 2;
        }
#endif

        // The worst-case output of a frame, in samples. Deliberately ignores the
        // single-channel StereoModes: a stereo frame decoded to mono needs only half
        // this, but callers sizing a buffer from the frame header alone shouldn't have
        // to know that.
        static int RequiredSampleCount(IMpegFrame frame)
        {
            return (frame.ChannelMode == MpegChannelMode.Mono ? 1 : 2) * frame.SampleCount;
        }

        /// <summary>
        /// Reset the decoder.
        /// </summary>
        public void Reset()
        {
            // the synthesis filters need to be cleared
            if (_layerIDecoder != null)
            {
                _layerIDecoder.ResetForSeek();
            }
            if (_layerIIDecoder != null)
            {
                _layerIIDecoder.ResetForSeek();
            }
            if (_layerIIIDecoder != null)
            {
                _layerIIIDecoder.ResetForSeek();
            }
        }
    }
}

// ---- Decoder/BitReservoir.cs ----
namespace NLayer.Decoder
{
    class BitReservoir
    {
        // Per the spec, the maximum buffer size for layer III is 7680 bits, which is 960 bytes.
        // The only catch is if we're decoding a "free" frame, which could be a lot more (since
        //  some encoders allow higher bitrates to maintain audio transparency).
        byte[] _buf = new byte[8192];
        int _start = 0, _end = -1, _bitsLeft = 0;

        // _end wraps to -1 when the ring fills exactly to its last byte, so it can't also be used
        //  to detect "nothing written since construction / Reset()".  Track that separately.
        bool _hasData = false;
        long _bitsRead = 0L;

        static int GetSlots(IMpegFrame frame)
        {
            var cnt = frame.FrameLength - 4;
            if (frame.HasCrc) cnt -= 2;

            if (frame.Version == MpegVersion.Version1 && frame.ChannelMode != MpegChannelMode.Mono) return cnt - 32;
            if (frame.Version > MpegVersion.Version1 && frame.ChannelMode == MpegChannelMode.Mono) return cnt - 9;
            return cnt - 17;

        }

        public bool AddBits(IMpegFrame frame, int overlap)
        {
            var originalEnd = _end;
            var wasEmpty = !_hasData;

            var slots = GetSlots(frame);
            while (--slots >= 0)
            {
                var temp = frame.ReadBits(8);
                if (temp == -1) throw new System.IO.InvalidDataException("Frame did not have enough bytes!");
                _buf[++_end] = (byte)temp;
                if (_end == _buf.Length - 1) _end = -1;
            }

            _hasData = true;
            _bitsLeft = 8;
            if (wasEmpty)
            {
                // it's either the start of the stream or we've reset...  only return true if overlap says this frame is enough
                return overlap == 0;
            }
            else
            {
                // it's not the start of the stream so calculate _start based on whether we have enough bytes left

                // if we have enough bytes, reset start to match overlap
                if ((originalEnd + 1 - _start + _buf.Length) % _buf.Length >= overlap)
                {
                    _start = (originalEnd + 1 - overlap + _buf.Length) % _buf.Length;
                    return true;
                }
                // otherwise, just set start to match the start of the frame (we probably skipped a frame)
                else
                {
                    _start = (originalEnd + overlap) % _buf.Length;
                    return false;
                }
            }
        }

        public int GetBits(int count)
        {
            int bitsRead;
            var bits = TryPeekBits(count, out bitsRead);
            if (bitsRead < count) throw new System.IO.InvalidDataException("Reservoir did not have enough bytes!");

            SkipBits(count);

            return bits;
        }

        public int Get1Bit()
        {
            // this is an optimized single-bit reader
            if (_bitsLeft == 0) throw new System.IO.InvalidDataException("Reservoir did not have enough bytes!");

            --_bitsLeft;
            ++_bitsRead;
            var val = (_buf[_start] >> _bitsLeft) & 1;

            if (_bitsLeft == 0 && (_start = (_start + 1) % _buf.Length) != _end + 1)
            {
                _bitsLeft = 8;
            }

            return val;
        }

        public int TryPeekBits(int count, out int readCount)
        {
            if (count < 0 || count > 32) throw new ArgumentOutOfRangeException("count", "Must return between 0 and 32 bits!");

            // if we don't have any bits left, just return no bits read
            if (_bitsLeft == 0 || count == 0)
            {
                readCount = 0;
                return 0;
            }

            // get bits from the current start of the reservoir
            var bits = (int)_buf[_start];
            if (count < _bitsLeft)
            {
                // just grab the bits, adjust the "left" count, and return
                bits >>= _bitsLeft - count;
                bits &= ((1 << count) - 1);
                readCount = count;
                return bits;
            }

            // we have to do it the hard way...
            bits &= ((1 << _bitsLeft) - 1);
            count -= _bitsLeft;
            readCount = _bitsLeft;

            var resStart = _start;

            // arg... gotta grab some more bits...
            while (count > 0)
            {
                // advance the start marker, and if we just advanced it past the end of the buffer, bail
                if ((resStart = (resStart + 1) % _buf.Length) == _end + 1)
                {
                    break;
                }

                // figure out how many bits to pull from it
                var bitsToRead = Math.Min(count, 8);

                // move the existing bits over
                bits <<= bitsToRead;
                bits |= (_buf[resStart] >> ((8 - bitsToRead) % 8));

                // update our count
                count -= bitsToRead;

                // update our remaining bits
                readCount += bitsToRead;
            }

            return bits;
        }

        public int BitsAvailable
        {
            get
            {
                if (_bitsLeft > 0)
                {
                    return (((_end + _buf.Length) - _start) % _buf.Length) * 8 + _bitsLeft;
                }
                return 0;
            }
        }

        public long BitsRead
        {
            get { return _bitsRead; }
        }

        public void SkipBits(int count)
        {
            if (count > 0)
            {
                // make sure we have enough bits to skip
                if (count > BitsAvailable) throw new ArgumentOutOfRangeException("count");

                // now calculate the new positions
                var offset = (8 - _bitsLeft) + count;
                _start = ((offset / 8) + _start) % _buf.Length;
                _bitsLeft = 8 - (offset % 8);

                _bitsRead += count;
            }
        }

        public void RewindBits(int count)
        {
            _bitsLeft += count;
            _bitsRead -= count;
            while (_bitsLeft > 8)
            {
                --_start;
                _bitsLeft -= 8;
            }
            while (_start < 0)
            {
                _start += _buf.Length;
            }
        }

        public void FlushBits()
        {
            if (_bitsLeft < 8)
            {
                SkipBits(_bitsLeft);
            }
        }

        public void Reset()
        {
            _start = 0;
            _end = -1;
            _bitsLeft = 0;
            _hasData = false;
        }
    }
}

// ---- Decoder/FrameBase.cs ----
namespace NLayer.Decoder
{
    abstract class FrameBase
    {
        static int _totalAllocation = 0;
        static internal int TotalAllocation
        {
            get { return System.Threading.Interlocked.CompareExchange(ref _totalAllocation, 0, 0); }
        }

        internal long Offset { get; private set; }
        internal int Length { get; set; }

        MpegStreamReader _reader;

        byte[] _savedBuffer;

        protected FrameBase() { }

        internal bool Validate(long offset, MpegStreamReader reader)
        {
            Offset = offset;
            _reader = reader;

            var len = Validate();

            if (len > 0)
            {
                Length = len;
                return true;
            }
            return false;
        }

        protected int Read(int offset, byte[] buffer)
        {
            return Read(offset, buffer, 0, buffer.Length);
        }

        protected int Read(int offset, byte[] buffer, int index, int count)
        {
            if (_savedBuffer != null)
            {
                if (index < 0 || index + count > buffer.Length) return 0;   // check against caller's buffer
                if (offset < 0 || offset >= _savedBuffer.Length) return 0;  // check against saved buffer
                if (offset + count > _savedBuffer.Length) count = _savedBuffer.Length - index;  // twiddle the size as needed

                Array.Copy(_savedBuffer, offset, buffer, index, count);
                return count;
            }
            else
            {
                return _reader.Read(Offset + offset, buffer, index, count);
            }
        }

        protected int ReadByte(int offset)
        {
            if (_savedBuffer != null)
            {
                if (offset < 0) throw new ArgumentOutOfRangeException();
                if (offset >= _savedBuffer.Length) return -1;

                return (int)_savedBuffer[offset];
            }
            else
            {
                return _reader.ReadByte(Offset + offset);
            }
        }

        /// <summary>
        /// Called to validate the frame header
        /// </summary>
        /// <returns>The length of the frame, or -1 if frame is invalid</returns>
        abstract protected int Validate();

        internal void SaveBuffer()
        {
            _savedBuffer = new byte[Length];
            _reader.Read(Offset, _savedBuffer, 0, Length);
            System.Threading.Interlocked.Add(ref _totalAllocation, Length);
        }

        internal void ClearBuffer()
        {
            System.Threading.Interlocked.Add(ref _totalAllocation, -Length);
            _savedBuffer = null;
        }

        /// <summary>
        /// Called when the stream is not "seek-able"
        /// </summary>
        virtual internal void Parse() { }
    }
}

// ---- Decoder/Huffman.cs ----
namespace NLayer.Decoder
{
    class Huffman
    {
        #region Hardcoded Tables (from the spec)

        static readonly byte[][,] _codeTables =
        {
            new byte[,] // 1
            {
                {0x02, 0x01}, {0x00, 0x00}, {0x02, 0x01}, {0x00, 0x10},
                {0x02, 0x01}, {0x00, 0x01}, {0x00, 0x11},
            },
            new byte[,] // 2
            {
                {0x02, 0x01}, {0x00, 0x00}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x10}, {0x00, 0x01}, {0x02, 0x01}, {0x00, 0x11},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x20}, {0x00, 0x21},
                {0x02, 0x01}, {0x00, 0x12}, {0x02, 0x01}, {0x00, 0x02},
                {0x00, 0x22},
            },
            new byte[,] // 3
            {
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x00}, {0x00, 0x01},
                {0x02, 0x01}, {0x00, 0x11}, {0x02, 0x01}, {0x00, 0x10},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x20}, {0x00, 0x21},
                {0x02, 0x01}, {0x00, 0x12}, {0x02, 0x01}, {0x00, 0x02},
                {0x00, 0x22},
            },
            new byte[,] // 5
            {
                {0x02, 0x01}, {0x00, 0x00}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x10}, {0x00, 0x01}, {0x02, 0x01}, {0x00, 0x11},
                {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x20},
                {0x00, 0x02}, {0x02, 0x01}, {0x00, 0x21}, {0x00, 0x12},
                {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x22},
                {0x00, 0x30}, {0x02, 0x01}, {0x00, 0x03}, {0x00, 0x13},
                {0x02, 0x01}, {0x00, 0x31}, {0x02, 0x01}, {0x00, 0x32},
                {0x02, 0x01}, {0x00, 0x23}, {0x00, 0x33},
            },
            new byte[,] // 6
            {
                {0x06, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x00},
                {0x00, 0x10}, {0x00, 0x11}, {0x06, 0x01}, {0x02, 0x01},
                {0x00, 0x01}, {0x02, 0x01}, {0x00, 0x20}, {0x00, 0x21},
                {0x06, 0x01}, {0x02, 0x01}, {0x00, 0x12}, {0x02, 0x01},
                {0x00, 0x02}, {0x00, 0x22}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x31}, {0x00, 0x13}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x30}, {0x00, 0x32}, {0x02, 0x01}, {0x00, 0x23},
                {0x02, 0x01}, {0x00, 0x03}, {0x00, 0x33},
            },
            new byte[,] // 7
            {
                {0x02, 0x01}, {0x00, 0x00}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x10}, {0x00, 0x01}, {0x08, 0x01}, {0x02, 0x01},
                {0x00, 0x11}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x20},
                {0x00, 0x02}, {0x00, 0x21}, {0x12, 0x01}, {0x06, 0x01},
                {0x02, 0x01}, {0x00, 0x12}, {0x02, 0x01}, {0x00, 0x22},
                {0x00, 0x30}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x31},
                {0x00, 0x13}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x03},
                {0x00, 0x32}, {0x02, 0x01}, {0x00, 0x23}, {0x00, 0x04},
                {0x0a, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x40},
                {0x00, 0x41}, {0x02, 0x01}, {0x00, 0x14}, {0x02, 0x01},
                {0x00, 0x42}, {0x00, 0x24}, {0x0c, 0x01}, {0x06, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x33}, {0x00, 0x43},
                {0x00, 0x50}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x34},
                {0x00, 0x05}, {0x00, 0x51}, {0x06, 0x01}, {0x02, 0x01},
                {0x00, 0x15}, {0x02, 0x01}, {0x00, 0x52}, {0x00, 0x25},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x44}, {0x00, 0x35},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x53}, {0x00, 0x54},
                {0x02, 0x01}, {0x00, 0x45}, {0x00, 0x55},
            },
            new byte[,] // 8
            {
                {0x06, 0x01}, {0x02, 0x01}, {0x00, 0x00}, {0x02, 0x01},
                {0x00, 0x10}, {0x00, 0x01}, {0x02, 0x01}, {0x00, 0x11},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x21}, {0x00, 0x12},
                {0x0e, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x20},
                {0x00, 0x02}, {0x02, 0x01}, {0x00, 0x22}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x30}, {0x00, 0x03}, {0x02, 0x01},
                {0x00, 0x31}, {0x00, 0x13}, {0x0e, 0x01}, {0x08, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x32}, {0x00, 0x23},
                {0x02, 0x01}, {0x00, 0x40}, {0x00, 0x04}, {0x02, 0x01},
                {0x00, 0x41}, {0x02, 0x01}, {0x00, 0x14}, {0x00, 0x42},
                {0x0c, 0x01}, {0x06, 0x01}, {0x02, 0x01}, {0x00, 0x24},
                {0x02, 0x01}, {0x00, 0x33}, {0x00, 0x50}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x43}, {0x00, 0x34}, {0x00, 0x51},
                {0x06, 0x01}, {0x02, 0x01}, {0x00, 0x15}, {0x02, 0x01},
                {0x00, 0x05}, {0x00, 0x52}, {0x06, 0x01}, {0x02, 0x01},
                {0x00, 0x25}, {0x02, 0x01}, {0x00, 0x44}, {0x00, 0x35},
                {0x02, 0x01}, {0x00, 0x53}, {0x02, 0x01}, {0x00, 0x45},
                {0x02, 0x01}, {0x00, 0x54}, {0x00, 0x55},
            },
            new byte[,] // 9
            {
                {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x00},
                {0x00, 0x10}, {0x02, 0x01}, {0x00, 0x01}, {0x00, 0x11},
                {0x0a, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x20},
                {0x00, 0x21}, {0x02, 0x01}, {0x00, 0x12}, {0x02, 0x01},
                {0x00, 0x02}, {0x00, 0x22}, {0x0c, 0x01}, {0x06, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x30}, {0x00, 0x03},
                {0x00, 0x31}, {0x02, 0x01}, {0x00, 0x13}, {0x02, 0x01},
                {0x00, 0x32}, {0x00, 0x23}, {0x0c, 0x01}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x41}, {0x00, 0x14}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x40}, {0x00, 0x33}, {0x02, 0x01},
                {0x00, 0x42}, {0x00, 0x24}, {0x0a, 0x01}, {0x06, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x04}, {0x00, 0x50},
                {0x00, 0x43}, {0x02, 0x01}, {0x00, 0x34}, {0x00, 0x51},
                {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x15},
                {0x00, 0x52}, {0x02, 0x01}, {0x00, 0x25}, {0x00, 0x44},
                {0x06, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x05},
                {0x00, 0x54}, {0x00, 0x53}, {0x02, 0x01}, {0x00, 0x35},
                {0x02, 0x01}, {0x00, 0x45}, {0x00, 0x55},
            },
            new byte[,] // 10
            {
                {0x02, 0x01}, {0x00, 0x00}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x10}, {0x00, 0x01}, {0x0a, 0x01}, {0x02, 0x01},
                {0x00, 0x11}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x20},
                {0x00, 0x02}, {0x02, 0x01}, {0x00, 0x21}, {0x00, 0x12},
                {0x1c, 0x01}, {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x22}, {0x00, 0x30}, {0x02, 0x01}, {0x00, 0x31},
                {0x00, 0x13}, {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x03}, {0x00, 0x32}, {0x02, 0x01}, {0x00, 0x23},
                {0x00, 0x40}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x41},
                {0x00, 0x14}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x04},
                {0x00, 0x33}, {0x02, 0x01}, {0x00, 0x42}, {0x00, 0x24},
                {0x1c, 0x01}, {0x0a, 0x01}, {0x06, 0x01}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x50}, {0x00, 0x05}, {0x00, 0x60},
                {0x02, 0x01}, {0x00, 0x61}, {0x00, 0x16}, {0x0c, 0x01},
                {0x06, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x43},
                {0x00, 0x34}, {0x00, 0x51}, {0x02, 0x01}, {0x00, 0x15},
                {0x02, 0x01}, {0x00, 0x52}, {0x00, 0x25}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x26}, {0x00, 0x36}, {0x00, 0x71},
                {0x14, 0x01}, {0x08, 0x01}, {0x02, 0x01}, {0x00, 0x17},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x44}, {0x00, 0x53},
                {0x00, 0x06}, {0x06, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x35}, {0x00, 0x45}, {0x00, 0x62}, {0x02, 0x01},
                {0x00, 0x70}, {0x02, 0x01}, {0x00, 0x07}, {0x00, 0x64},
                {0x0e, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x72},
                {0x00, 0x27}, {0x06, 0x01}, {0x02, 0x01}, {0x00, 0x63},
                {0x02, 0x01}, {0x00, 0x54}, {0x00, 0x55}, {0x02, 0x01},
                {0x00, 0x46}, {0x00, 0x73}, {0x08, 0x01}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x37}, {0x00, 0x65}, {0x02, 0x01},
                {0x00, 0x56}, {0x00, 0x74}, {0x06, 0x01}, {0x02, 0x01},
                {0x00, 0x47}, {0x02, 0x01}, {0x00, 0x66}, {0x00, 0x75},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x57}, {0x00, 0x76},
                {0x02, 0x01}, {0x00, 0x67}, {0x00, 0x77},
            },
            new byte[,] // 11
            {
                {0x06, 0x01}, {0x02, 0x01}, {0x00, 0x00}, {0x02, 0x01},
                {0x00, 0x10}, {0x00, 0x01}, {0x08, 0x01}, {0x02, 0x01},
                {0x00, 0x11}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x20},
                {0x00, 0x02}, {0x00, 0x12}, {0x18, 0x01}, {0x08, 0x01},
                {0x02, 0x01}, {0x00, 0x21}, {0x02, 0x01}, {0x00, 0x22},
                {0x02, 0x01}, {0x00, 0x30}, {0x00, 0x03}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x31}, {0x00, 0x13}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x32}, {0x00, 0x23}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x40}, {0x00, 0x04}, {0x02, 0x01},
                {0x00, 0x41}, {0x00, 0x14}, {0x1e, 0x01}, {0x10, 0x01},
                {0x0a, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x42},
                {0x00, 0x24}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x33},
                {0x00, 0x43}, {0x00, 0x50}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x34}, {0x00, 0x51}, {0x00, 0x61}, {0x06, 0x01},
                {0x02, 0x01}, {0x00, 0x16}, {0x02, 0x01}, {0x00, 0x06},
                {0x00, 0x26}, {0x02, 0x01}, {0x00, 0x62}, {0x02, 0x01},
                {0x00, 0x15}, {0x02, 0x01}, {0x00, 0x05}, {0x00, 0x52},
                {0x10, 0x01}, {0x0a, 0x01}, {0x06, 0x01}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x25}, {0x00, 0x44}, {0x00, 0x60},
                {0x02, 0x01}, {0x00, 0x63}, {0x00, 0x36}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x70}, {0x00, 0x17}, {0x00, 0x71},
                {0x10, 0x01}, {0x06, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x07}, {0x00, 0x64}, {0x00, 0x72}, {0x02, 0x01},
                {0x00, 0x27}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x53},
                {0x00, 0x35}, {0x02, 0x01}, {0x00, 0x54}, {0x00, 0x45},
                {0x0a, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x46},
                {0x00, 0x73}, {0x02, 0x01}, {0x00, 0x37}, {0x02, 0x01},
                {0x00, 0x65}, {0x00, 0x56}, {0x0a, 0x01}, {0x06, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x55}, {0x00, 0x57},
                {0x00, 0x74}, {0x02, 0x01}, {0x00, 0x47}, {0x00, 0x66},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x75}, {0x00, 0x76},
                {0x02, 0x01}, {0x00, 0x67}, {0x00, 0x77},
            },
            new byte[,] // 12
            {
                {0x0c, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x10},
                {0x00, 0x01}, {0x02, 0x01}, {0x00, 0x11}, {0x02, 0x01},
                {0x00, 0x00}, {0x02, 0x01}, {0x00, 0x20}, {0x00, 0x02},
                {0x10, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x21},
                {0x00, 0x12}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x22},
                {0x00, 0x31}, {0x02, 0x01}, {0x00, 0x13}, {0x02, 0x01},
                {0x00, 0x30}, {0x02, 0x01}, {0x00, 0x03}, {0x00, 0x40},
                {0x1a, 0x01}, {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x32}, {0x00, 0x23}, {0x02, 0x01}, {0x00, 0x41},
                {0x00, 0x33}, {0x0a, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x14}, {0x00, 0x42}, {0x02, 0x01}, {0x00, 0x24},
                {0x02, 0x01}, {0x00, 0x04}, {0x00, 0x50}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x43}, {0x00, 0x34}, {0x02, 0x01},
                {0x00, 0x51}, {0x00, 0x15}, {0x1c, 0x01}, {0x0e, 0x01},
                {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x52},
                {0x00, 0x25}, {0x02, 0x01}, {0x00, 0x53}, {0x00, 0x35},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x60}, {0x00, 0x16},
                {0x00, 0x61}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x62},
                {0x00, 0x26}, {0x06, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x05}, {0x00, 0x06}, {0x00, 0x44}, {0x02, 0x01},
                {0x00, 0x54}, {0x00, 0x45}, {0x12, 0x01}, {0x0a, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x63}, {0x00, 0x36},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x70}, {0x00, 0x07},
                {0x00, 0x71}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x17},
                {0x00, 0x64}, {0x02, 0x01}, {0x00, 0x46}, {0x00, 0x72},
                {0x0a, 0x01}, {0x06, 0x01}, {0x02, 0x01}, {0x00, 0x27},
                {0x02, 0x01}, {0x00, 0x55}, {0x00, 0x73}, {0x02, 0x01},
                {0x00, 0x37}, {0x00, 0x56}, {0x08, 0x01}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x65}, {0x00, 0x74}, {0x02, 0x01},
                {0x00, 0x47}, {0x00, 0x66}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x75}, {0x00, 0x57}, {0x02, 0x01}, {0x00, 0x76},
                {0x02, 0x01}, {0x00, 0x67}, {0x00, 0x77},
            },
            new byte[,] // 13
            {
                {0x02, 0x01}, {0x00, 0x00}, {0x06, 0x01}, {0x02, 0x01},
                {0x00, 0x10}, {0x02, 0x01}, {0x00, 0x01}, {0x00, 0x11},
                {0x1c, 0x01}, {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x20}, {0x00, 0x02}, {0x02, 0x01}, {0x00, 0x21},
                {0x00, 0x12}, {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x22}, {0x00, 0x30}, {0x02, 0x01}, {0x00, 0x03},
                {0x00, 0x31}, {0x06, 0x01}, {0x02, 0x01}, {0x00, 0x13},
                {0x02, 0x01}, {0x00, 0x32}, {0x00, 0x23}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x40}, {0x00, 0x04}, {0x00, 0x41},
                {0x46, 0x01}, {0x1c, 0x01}, {0x0e, 0x01}, {0x06, 0x01},
                {0x02, 0x01}, {0x00, 0x14}, {0x02, 0x01}, {0x00, 0x33},
                {0x00, 0x42}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x24},
                {0x00, 0x50}, {0x02, 0x01}, {0x00, 0x43}, {0x00, 0x34},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x51}, {0x00, 0x15},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x05}, {0x00, 0x52},
                {0x02, 0x01}, {0x00, 0x25}, {0x02, 0x01}, {0x00, 0x44},
                {0x00, 0x53}, {0x0e, 0x01}, {0x08, 0x01}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x60}, {0x00, 0x06}, {0x02, 0x01},
                {0x00, 0x61}, {0x00, 0x16}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x80}, {0x00, 0x08}, {0x00, 0x81}, {0x10, 0x01},
                {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x35},
                {0x00, 0x62}, {0x02, 0x01}, {0x00, 0x26}, {0x00, 0x54},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x45}, {0x00, 0x63},
                {0x02, 0x01}, {0x00, 0x36}, {0x00, 0x70}, {0x06, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x07}, {0x00, 0x55},
                {0x00, 0x71}, {0x02, 0x01}, {0x00, 0x17}, {0x02, 0x01},
                {0x00, 0x27}, {0x00, 0x37}, {0x48, 0x01}, {0x18, 0x01},
                {0x0c, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x18},
                {0x00, 0x82}, {0x02, 0x01}, {0x00, 0x28}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x64}, {0x00, 0x46}, {0x00, 0x72},
                {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x84},
                {0x00, 0x48}, {0x02, 0x01}, {0x00, 0x90}, {0x00, 0x09},
                {0x02, 0x01}, {0x00, 0x91}, {0x00, 0x19}, {0x18, 0x01},
                {0x0e, 0x01}, {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x73}, {0x00, 0x65}, {0x02, 0x01}, {0x00, 0x56},
                {0x00, 0x74}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x47},
                {0x00, 0x66}, {0x00, 0x83}, {0x06, 0x01}, {0x02, 0x01},
                {0x00, 0x38}, {0x02, 0x01}, {0x00, 0x75}, {0x00, 0x57},
                {0x02, 0x01}, {0x00, 0x92}, {0x00, 0x29}, {0x0e, 0x01},
                {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x67},
                {0x00, 0x85}, {0x02, 0x01}, {0x00, 0x58}, {0x00, 0x39},
                {0x02, 0x01}, {0x00, 0x93}, {0x02, 0x01}, {0x00, 0x49},
                {0x00, 0x86}, {0x06, 0x01}, {0x02, 0x01}, {0x00, 0xa0},
                {0x02, 0x01}, {0x00, 0x68}, {0x00, 0x0a}, {0x02, 0x01},
                {0x00, 0xa1}, {0x00, 0x1a}, {0x44, 0x01}, {0x18, 0x01},
                {0x0c, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xa2},
                {0x00, 0x2a}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x95},
                {0x00, 0x59}, {0x02, 0x01}, {0x00, 0xa3}, {0x00, 0x3a},
                {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x4a},
                {0x00, 0x96}, {0x02, 0x01}, {0x00, 0xb0}, {0x00, 0x0b},
                {0x02, 0x01}, {0x00, 0xb1}, {0x00, 0x1b}, {0x14, 0x01},
                {0x08, 0x01}, {0x02, 0x01}, {0x00, 0xb2}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x76}, {0x00, 0x77}, {0x00, 0x94},
                {0x06, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x87},
                {0x00, 0x78}, {0x00, 0xa4}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x69}, {0x00, 0xa5}, {0x00, 0x2b}, {0x0c, 0x01},
                {0x06, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x5a},
                {0x00, 0x88}, {0x00, 0xb3}, {0x02, 0x01}, {0x00, 0x3b},
                {0x02, 0x01}, {0x00, 0x79}, {0x00, 0xa6}, {0x06, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x6a}, {0x00, 0xb4},
                {0x00, 0xc0}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x0c},
                {0x00, 0x98}, {0x00, 0xc1}, {0x3c, 0x01}, {0x16, 0x01},
                {0x0a, 0x01}, {0x06, 0x01}, {0x02, 0x01}, {0x00, 0x1c},
                {0x02, 0x01}, {0x00, 0x89}, {0x00, 0xb5}, {0x02, 0x01},
                {0x00, 0x5b}, {0x00, 0xc2}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x2c}, {0x00, 0x3c}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0xb6}, {0x00, 0x6b}, {0x02, 0x01}, {0x00, 0xc4},
                {0x00, 0x4c}, {0x10, 0x01}, {0x08, 0x01}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0xa8}, {0x00, 0x8a}, {0x02, 0x01},
                {0x00, 0xd0}, {0x00, 0x0d}, {0x02, 0x01}, {0x00, 0xd1},
                {0x02, 0x01}, {0x00, 0x4b}, {0x02, 0x01}, {0x00, 0x97},
                {0x00, 0xa7}, {0x0c, 0x01}, {0x06, 0x01}, {0x02, 0x01},
                {0x00, 0xc3}, {0x02, 0x01}, {0x00, 0x7a}, {0x00, 0x99},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xc5}, {0x00, 0x5c},
                {0x00, 0xb7}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x1d},
                {0x00, 0xd2}, {0x02, 0x01}, {0x00, 0x2d}, {0x02, 0x01},
                {0x00, 0x7b}, {0x00, 0xd3}, {0x34, 0x01}, {0x1c, 0x01},
                {0x0c, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x3d},
                {0x00, 0xc6}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x6c},
                {0x00, 0xa9}, {0x02, 0x01}, {0x00, 0x9a}, {0x00, 0xd4},
                {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xb8},
                {0x00, 0x8b}, {0x02, 0x01}, {0x00, 0x4d}, {0x00, 0xc7},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x7c}, {0x00, 0xd5},
                {0x02, 0x01}, {0x00, 0x5d}, {0x00, 0xe0}, {0x0a, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xe1}, {0x00, 0x1e},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x0e}, {0x00, 0x2e},
                {0x00, 0xe2}, {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0xe3}, {0x00, 0x6d}, {0x02, 0x01}, {0x00, 0x8c},
                {0x00, 0xe4}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xe5},
                {0x00, 0xba}, {0x00, 0xf0}, {0x26, 0x01}, {0x10, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xf1}, {0x00, 0x1f},
                {0x06, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xaa},
                {0x00, 0x9b}, {0x00, 0xb9}, {0x02, 0x01}, {0x00, 0x3e},
                {0x02, 0x01}, {0x00, 0xd6}, {0x00, 0xc8}, {0x0c, 0x01},
                {0x06, 0x01}, {0x02, 0x01}, {0x00, 0x4e}, {0x02, 0x01},
                {0x00, 0xd7}, {0x00, 0x7d}, {0x02, 0x01}, {0x00, 0xab},
                {0x02, 0x01}, {0x00, 0x5e}, {0x00, 0xc9}, {0x06, 0x01},
                {0x02, 0x01}, {0x00, 0x0f}, {0x02, 0x01}, {0x00, 0x9c},
                {0x00, 0x6e}, {0x02, 0x01}, {0x00, 0xf2}, {0x00, 0x2f},
                {0x20, 0x01}, {0x10, 0x01}, {0x06, 0x01}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0xd8}, {0x00, 0x8d}, {0x00, 0x3f},
                {0x06, 0x01}, {0x02, 0x01}, {0x00, 0xf3}, {0x02, 0x01},
                {0x00, 0xe6}, {0x00, 0xca}, {0x02, 0x01}, {0x00, 0xf4},
                {0x00, 0x4f}, {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0xbb}, {0x00, 0xac}, {0x02, 0x01}, {0x00, 0xe7},
                {0x00, 0xf5}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xd9},
                {0x00, 0x9d}, {0x02, 0x01}, {0x00, 0x5f}, {0x00, 0xe8},
                {0x1e, 0x01}, {0x0c, 0x01}, {0x06, 0x01}, {0x02, 0x01},
                {0x00, 0x6f}, {0x02, 0x01}, {0x00, 0xf6}, {0x00, 0xcb},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xbc}, {0x00, 0xad},
                {0x00, 0xda}, {0x08, 0x01}, {0x02, 0x01}, {0x00, 0xf7},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x7e}, {0x00, 0x7f},
                {0x00, 0x8e}, {0x06, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x9e}, {0x00, 0xae}, {0x00, 0xcc}, {0x02, 0x01},
                {0x00, 0xf8}, {0x00, 0x8f}, {0x12, 0x01}, {0x08, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xdb}, {0x00, 0xbd},
                {0x02, 0x01}, {0x00, 0xea}, {0x00, 0xf9}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x9f}, {0x00, 0xeb}, {0x02, 0x01},
                {0x00, 0xbe}, {0x02, 0x01}, {0x00, 0xcd}, {0x00, 0xfa},
                {0x0e, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xdd},
                {0x00, 0xec}, {0x06, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0xe9}, {0x00, 0xaf}, {0x00, 0xdc}, {0x02, 0x01},
                {0x00, 0xce}, {0x00, 0xfb}, {0x08, 0x01}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0xbf}, {0x00, 0xde}, {0x02, 0x01},
                {0x00, 0xcf}, {0x00, 0xee}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0xdf}, {0x00, 0xef}, {0x02, 0x01}, {0x00, 0xff},
                {0x02, 0x01}, {0x00, 0xed}, {0x02, 0x01}, {0x00, 0xfd},
                {0x02, 0x01}, {0x00, 0xfc}, {0x00, 0xfe},
            },
            new byte[,] // 15
            {
                {0x10, 0x01}, {0x06, 0x01}, {0x02, 0x01}, {0x00, 0x00},
                {0x02, 0x01}, {0x00, 0x10}, {0x00, 0x01}, {0x02, 0x01},
                {0x00, 0x11}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x20},
                {0x00, 0x02}, {0x02, 0x01}, {0x00, 0x21}, {0x00, 0x12},
                {0x32, 0x01}, {0x10, 0x01}, {0x06, 0x01}, {0x02, 0x01},
                {0x00, 0x22}, {0x02, 0x01}, {0x00, 0x30}, {0x00, 0x31},
                {0x06, 0x01}, {0x02, 0x01}, {0x00, 0x13}, {0x02, 0x01},
                {0x00, 0x03}, {0x00, 0x40}, {0x02, 0x01}, {0x00, 0x32},
                {0x00, 0x23}, {0x0e, 0x01}, {0x06, 0x01}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x04}, {0x00, 0x14}, {0x00, 0x41},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x33}, {0x00, 0x42},
                {0x02, 0x01}, {0x00, 0x24}, {0x00, 0x43}, {0x0a, 0x01},
                {0x06, 0x01}, {0x02, 0x01}, {0x00, 0x34}, {0x02, 0x01},
                {0x00, 0x50}, {0x00, 0x05}, {0x02, 0x01}, {0x00, 0x51},
                {0x00, 0x15}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x52},
                {0x00, 0x25}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x44},
                {0x00, 0x53}, {0x00, 0x61}, {0x5a, 0x01}, {0x24, 0x01},
                {0x12, 0x01}, {0x0a, 0x01}, {0x06, 0x01}, {0x02, 0x01},
                {0x00, 0x35}, {0x02, 0x01}, {0x00, 0x60}, {0x00, 0x06},
                {0x02, 0x01}, {0x00, 0x16}, {0x00, 0x62}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x26}, {0x00, 0x54}, {0x02, 0x01},
                {0x00, 0x45}, {0x00, 0x63}, {0x0a, 0x01}, {0x06, 0x01},
                {0x02, 0x01}, {0x00, 0x36}, {0x02, 0x01}, {0x00, 0x70},
                {0x00, 0x07}, {0x02, 0x01}, {0x00, 0x71}, {0x00, 0x55},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x17}, {0x00, 0x64},
                {0x02, 0x01}, {0x00, 0x72}, {0x00, 0x27}, {0x18, 0x01},
                {0x10, 0x01}, {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x46}, {0x00, 0x73}, {0x02, 0x01}, {0x00, 0x37},
                {0x00, 0x65}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x56},
                {0x00, 0x80}, {0x02, 0x01}, {0x00, 0x08}, {0x00, 0x74},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x81}, {0x00, 0x18},
                {0x02, 0x01}, {0x00, 0x82}, {0x00, 0x28}, {0x10, 0x01},
                {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x47},
                {0x00, 0x66}, {0x02, 0x01}, {0x00, 0x83}, {0x00, 0x38},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x75}, {0x00, 0x57},
                {0x02, 0x01}, {0x00, 0x84}, {0x00, 0x48}, {0x06, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x90}, {0x00, 0x19},
                {0x00, 0x91}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x92},
                {0x00, 0x76}, {0x02, 0x01}, {0x00, 0x67}, {0x00, 0x29},
                {0x5c, 0x01}, {0x24, 0x01}, {0x12, 0x01}, {0x0a, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x85}, {0x00, 0x58},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x09}, {0x00, 0x77},
                {0x00, 0x93}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x39},
                {0x00, 0x94}, {0x02, 0x01}, {0x00, 0x49}, {0x00, 0x86},
                {0x0a, 0x01}, {0x06, 0x01}, {0x02, 0x01}, {0x00, 0x68},
                {0x02, 0x01}, {0x00, 0xa0}, {0x00, 0x0a}, {0x02, 0x01},
                {0x00, 0xa1}, {0x00, 0x1a}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0xa2}, {0x00, 0x2a}, {0x02, 0x01}, {0x00, 0x95},
                {0x00, 0x59}, {0x1a, 0x01}, {0x0e, 0x01}, {0x06, 0x01},
                {0x02, 0x01}, {0x00, 0xa3}, {0x02, 0x01}, {0x00, 0x3a},
                {0x00, 0x87}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x78},
                {0x00, 0xa4}, {0x02, 0x01}, {0x00, 0x4a}, {0x00, 0x96},
                {0x06, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x69},
                {0x00, 0xb0}, {0x00, 0xb1}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x1b}, {0x00, 0xa5}, {0x00, 0xb2}, {0x0e, 0x01},
                {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x5a},
                {0x00, 0x2b}, {0x02, 0x01}, {0x00, 0x88}, {0x00, 0x97},
                {0x02, 0x01}, {0x00, 0xb3}, {0x02, 0x01}, {0x00, 0x79},
                {0x00, 0x3b}, {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x6a}, {0x00, 0xb4}, {0x02, 0x01}, {0x00, 0x4b},
                {0x00, 0xc1}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x98},
                {0x00, 0x89}, {0x02, 0x01}, {0x00, 0x1c}, {0x00, 0xb5},
                {0x50, 0x01}, {0x22, 0x01}, {0x10, 0x01}, {0x06, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x5b}, {0x00, 0x2c},
                {0x00, 0xc2}, {0x06, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x0b}, {0x00, 0xc0}, {0x00, 0xa6}, {0x02, 0x01},
                {0x00, 0xa7}, {0x00, 0x7a}, {0x0a, 0x01}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0xc3}, {0x00, 0x3c}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x0c}, {0x00, 0x99}, {0x00, 0xb6},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x6b}, {0x00, 0xc4},
                {0x02, 0x01}, {0x00, 0x4c}, {0x00, 0xa8}, {0x14, 0x01},
                {0x0a, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x8a},
                {0x00, 0xc5}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xd0},
                {0x00, 0x5c}, {0x00, 0xd1}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0xb7}, {0x00, 0x7b}, {0x02, 0x01}, {0x00, 0x1d},
                {0x02, 0x01}, {0x00, 0x0d}, {0x00, 0x2d}, {0x0c, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xd2}, {0x00, 0xd3},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x3d}, {0x00, 0xc6},
                {0x02, 0x01}, {0x00, 0x6c}, {0x00, 0xa9}, {0x06, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x9a}, {0x00, 0xb8},
                {0x00, 0xd4}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x8b},
                {0x00, 0x4d}, {0x02, 0x01}, {0x00, 0xc7}, {0x00, 0x7c},
                {0x44, 0x01}, {0x22, 0x01}, {0x12, 0x01}, {0x0a, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xd5}, {0x00, 0x5d},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xe0}, {0x00, 0x0e},
                {0x00, 0xe1}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x1e},
                {0x00, 0xe2}, {0x02, 0x01}, {0x00, 0xaa}, {0x00, 0x2e},
                {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xb9},
                {0x00, 0x9b}, {0x02, 0x01}, {0x00, 0xe3}, {0x00, 0xd6},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x6d}, {0x00, 0x3e},
                {0x02, 0x01}, {0x00, 0xc8}, {0x00, 0x8c}, {0x10, 0x01},
                {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xe4},
                {0x00, 0x4e}, {0x02, 0x01}, {0x00, 0xd7}, {0x00, 0x7d},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xe5}, {0x00, 0xba},
                {0x02, 0x01}, {0x00, 0xab}, {0x00, 0x5e}, {0x08, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xc9}, {0x00, 0x9c},
                {0x02, 0x01}, {0x00, 0xf1}, {0x00, 0x1f}, {0x06, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xf0}, {0x00, 0x6e},
                {0x00, 0xf2}, {0x02, 0x01}, {0x00, 0x2f}, {0x00, 0xe6},
                {0x26, 0x01}, {0x12, 0x01}, {0x08, 0x01}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0xd8}, {0x00, 0xf3}, {0x02, 0x01},
                {0x00, 0x3f}, {0x00, 0xf4}, {0x06, 0x01}, {0x02, 0x01},
                {0x00, 0x4f}, {0x02, 0x01}, {0x00, 0x8d}, {0x00, 0xd9},
                {0x02, 0x01}, {0x00, 0xbb}, {0x00, 0xca}, {0x08, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xac}, {0x00, 0xe7},
                {0x02, 0x01}, {0x00, 0x7e}, {0x00, 0xf5}, {0x08, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x9d}, {0x00, 0x5f},
                {0x02, 0x01}, {0x00, 0xe8}, {0x00, 0x8e}, {0x02, 0x01},
                {0x00, 0xf6}, {0x00, 0xcb}, {0x22, 0x01}, {0x12, 0x01},
                {0x0a, 0x01}, {0x06, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x0f}, {0x00, 0xae}, {0x00, 0x6f}, {0x02, 0x01},
                {0x00, 0xbc}, {0x00, 0xda}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0xad}, {0x00, 0xf7}, {0x02, 0x01}, {0x00, 0x7f},
                {0x00, 0xe9}, {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x9e}, {0x00, 0xcc}, {0x02, 0x01}, {0x00, 0xf8},
                {0x00, 0x8f}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xdb},
                {0x00, 0xbd}, {0x02, 0x01}, {0x00, 0xea}, {0x00, 0xf9},
                {0x10, 0x01}, {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x9f}, {0x00, 0xdc}, {0x02, 0x01}, {0x00, 0xcd},
                {0x00, 0xeb}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xbe},
                {0x00, 0xfa}, {0x02, 0x01}, {0x00, 0xaf}, {0x00, 0xdd},
                {0x0e, 0x01}, {0x06, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0xec}, {0x00, 0xce}, {0x00, 0xfb}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0xbf}, {0x00, 0xed}, {0x02, 0x01},
                {0x00, 0xde}, {0x00, 0xfc}, {0x06, 0x01}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0xcf}, {0x00, 0xfd}, {0x00, 0xee},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xdf}, {0x00, 0xfe},
                {0x02, 0x01}, {0x00, 0xef}, {0x00, 0xff},
            },
            new byte[,] // 16
            {
                {0x02, 0x01}, {0x00, 0x00}, {0x06, 0x01}, {0x02, 0x01},
                {0x00, 0x10}, {0x02, 0x01}, {0x00, 0x01}, {0x00, 0x11},
                {0x2a, 0x01}, {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x20}, {0x00, 0x02}, {0x02, 0x01}, {0x00, 0x21},
                {0x00, 0x12}, {0x0a, 0x01}, {0x06, 0x01}, {0x02, 0x01},
                {0x00, 0x22}, {0x02, 0x01}, {0x00, 0x30}, {0x00, 0x03},
                {0x02, 0x01}, {0x00, 0x31}, {0x00, 0x13}, {0x0a, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x32}, {0x00, 0x23},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x40}, {0x00, 0x04},
                {0x00, 0x41}, {0x06, 0x01}, {0x02, 0x01}, {0x00, 0x14},
                {0x02, 0x01}, {0x00, 0x33}, {0x00, 0x42}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x24}, {0x00, 0x50}, {0x02, 0x01},
                {0x00, 0x43}, {0x00, 0x34}, {0x8a, 0x01}, {0x28, 0x01},
                {0x10, 0x01}, {0x06, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x05}, {0x00, 0x15}, {0x00, 0x51}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x52}, {0x00, 0x25}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x44}, {0x00, 0x35}, {0x00, 0x53},
                {0x0a, 0x01}, {0x06, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x60}, {0x00, 0x06}, {0x00, 0x61}, {0x02, 0x01},
                {0x00, 0x16}, {0x00, 0x62}, {0x08, 0x01}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x26}, {0x00, 0x54}, {0x02, 0x01},
                {0x00, 0x45}, {0x00, 0x63}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x36}, {0x00, 0x70}, {0x00, 0x71}, {0x28, 0x01},
                {0x12, 0x01}, {0x08, 0x01}, {0x02, 0x01}, {0x00, 0x17},
                {0x02, 0x01}, {0x00, 0x07}, {0x02, 0x01}, {0x00, 0x55},
                {0x00, 0x64}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x72},
                {0x00, 0x27}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x46},
                {0x00, 0x65}, {0x00, 0x73}, {0x0a, 0x01}, {0x06, 0x01},
                {0x02, 0x01}, {0x00, 0x37}, {0x02, 0x01}, {0x00, 0x56},
                {0x00, 0x08}, {0x02, 0x01}, {0x00, 0x80}, {0x00, 0x81},
                {0x06, 0x01}, {0x02, 0x01}, {0x00, 0x18}, {0x02, 0x01},
                {0x00, 0x74}, {0x00, 0x47}, {0x02, 0x01}, {0x00, 0x82},
                {0x02, 0x01}, {0x00, 0x28}, {0x00, 0x66}, {0x18, 0x01},
                {0x0e, 0x01}, {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x83}, {0x00, 0x38}, {0x02, 0x01}, {0x00, 0x75},
                {0x00, 0x84}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x48},
                {0x00, 0x90}, {0x00, 0x91}, {0x06, 0x01}, {0x02, 0x01},
                {0x00, 0x19}, {0x02, 0x01}, {0x00, 0x09}, {0x00, 0x76},
                {0x02, 0x01}, {0x00, 0x92}, {0x00, 0x29}, {0x0e, 0x01},
                {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x85},
                {0x00, 0x58}, {0x02, 0x01}, {0x00, 0x93}, {0x00, 0x39},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xa0}, {0x00, 0x0a},
                {0x00, 0x1a}, {0x08, 0x01}, {0x02, 0x01}, {0x00, 0xa2},
                {0x02, 0x01}, {0x00, 0x67}, {0x02, 0x01}, {0x00, 0x57},
                {0x00, 0x49}, {0x06, 0x01}, {0x02, 0x01}, {0x00, 0x94},
                {0x02, 0x01}, {0x00, 0x77}, {0x00, 0x86}, {0x02, 0x01},
                {0x00, 0xa1}, {0x02, 0x01}, {0x00, 0x68}, {0x00, 0x95},
                {0xdc, 0x01}, {0x7e, 0x01}, {0x32, 0x01}, {0x1a, 0x01},
                {0x0c, 0x01}, {0x06, 0x01}, {0x02, 0x01}, {0x00, 0x2a},
                {0x02, 0x01}, {0x00, 0x59}, {0x00, 0x3a}, {0x02, 0x01},
                {0x00, 0xa3}, {0x02, 0x01}, {0x00, 0x87}, {0x00, 0x78},
                {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xa4},
                {0x00, 0x4a}, {0x02, 0x01}, {0x00, 0x96}, {0x00, 0x69},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xb0}, {0x00, 0x0b},
                {0x00, 0xb1}, {0x0a, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x1b}, {0x00, 0xb2}, {0x02, 0x01}, {0x00, 0x2b},
                {0x02, 0x01}, {0x00, 0xa5}, {0x00, 0x5a}, {0x06, 0x01},
                {0x02, 0x01}, {0x00, 0xb3}, {0x02, 0x01}, {0x00, 0xa6},
                {0x00, 0x6a}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xb4},
                {0x00, 0x4b}, {0x02, 0x01}, {0x00, 0x0c}, {0x00, 0xc1},
                {0x1e, 0x01}, {0x0e, 0x01}, {0x06, 0x01}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0xb5}, {0x00, 0xc2}, {0x00, 0x2c},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xa7}, {0x00, 0xc3},
                {0x02, 0x01}, {0x00, 0x6b}, {0x00, 0xc4}, {0x08, 0x01},
                {0x02, 0x01}, {0x00, 0x1d}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x88}, {0x00, 0x97}, {0x00, 0x3b}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0xd1}, {0x00, 0xd2}, {0x02, 0x01},
                {0x00, 0x2d}, {0x00, 0xd3}, {0x12, 0x01}, {0x06, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x1e}, {0x00, 0x2e},
                {0x00, 0xe2}, {0x06, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x79}, {0x00, 0x98}, {0x00, 0xc0}, {0x02, 0x01},
                {0x00, 0x1c}, {0x02, 0x01}, {0x00, 0x89}, {0x00, 0x5b},
                {0x0e, 0x01}, {0x06, 0x01}, {0x02, 0x01}, {0x00, 0x3c},
                {0x02, 0x01}, {0x00, 0x7a}, {0x00, 0xb6}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x4c}, {0x00, 0x99}, {0x02, 0x01},
                {0x00, 0xa8}, {0x00, 0x8a}, {0x06, 0x01}, {0x02, 0x01},
                {0x00, 0x0d}, {0x02, 0x01}, {0x00, 0xc5}, {0x00, 0x5c},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x3d}, {0x00, 0xc6},
                {0x02, 0x01}, {0x00, 0x6c}, {0x00, 0x9a}, {0x58, 0x01},
                {0x56, 0x01}, {0x24, 0x01}, {0x10, 0x01}, {0x08, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x8b}, {0x00, 0x4d},
                {0x02, 0x01}, {0x00, 0xc7}, {0x00, 0x7c}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0xd5}, {0x00, 0x5d}, {0x02, 0x01},
                {0x00, 0xe0}, {0x00, 0x0e}, {0x08, 0x01}, {0x02, 0x01},
                {0x00, 0xe3}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xd0},
                {0x00, 0xb7}, {0x00, 0x7b}, {0x06, 0x01}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0xa9}, {0x00, 0xb8}, {0x00, 0xd4},
                {0x02, 0x01}, {0x00, 0xe1}, {0x02, 0x01}, {0x00, 0xaa},
                {0x00, 0xb9}, {0x18, 0x01}, {0x0a, 0x01}, {0x06, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x9b}, {0x00, 0xd6},
                {0x00, 0x6d}, {0x02, 0x01}, {0x00, 0x3e}, {0x00, 0xc8},
                {0x06, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x8c},
                {0x00, 0xe4}, {0x00, 0x4e}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0xd7}, {0x00, 0xe5}, {0x02, 0x01}, {0x00, 0xba},
                {0x00, 0xab}, {0x0c, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x9c}, {0x00, 0xe6}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x6e}, {0x00, 0xd8}, {0x02, 0x01}, {0x00, 0x8d},
                {0x00, 0xbb}, {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0xe7}, {0x00, 0x9d}, {0x02, 0x01}, {0x00, 0xe8},
                {0x00, 0x8e}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xcb},
                {0x00, 0xbc}, {0x00, 0x9e}, {0x00, 0xf1}, {0x02, 0x01},
                {0x00, 0x1f}, {0x02, 0x01}, {0x00, 0x0f}, {0x00, 0x2f},
                {0x42, 0x01}, {0x38, 0x01}, {0x02, 0x01}, {0x00, 0xf2},
                {0x34, 0x01}, {0x32, 0x01}, {0x14, 0x01}, {0x08, 0x01},
                {0x02, 0x01}, {0x00, 0xbd}, {0x02, 0x01}, {0x00, 0x5e},
                {0x02, 0x01}, {0x00, 0x7d}, {0x00, 0xc9}, {0x06, 0x01},
                {0x02, 0x01}, {0x00, 0xca}, {0x02, 0x01}, {0x00, 0xac},
                {0x00, 0x7e}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xda},
                {0x00, 0xad}, {0x00, 0xcc}, {0x0a, 0x01}, {0x06, 0x01},
                {0x02, 0x01}, {0x00, 0xae}, {0x02, 0x01}, {0x00, 0xdb},
                {0x00, 0xdc}, {0x02, 0x01}, {0x00, 0xcd}, {0x00, 0xbe},
                {0x06, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xeb},
                {0x00, 0xed}, {0x00, 0xee}, {0x06, 0x01}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0xd9}, {0x00, 0xea}, {0x00, 0xe9},
                {0x02, 0x01}, {0x00, 0xde}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0xdd}, {0x00, 0xec}, {0x00, 0xce}, {0x00, 0x3f},
                {0x00, 0xf0}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xf3},
                {0x00, 0xf4}, {0x02, 0x01}, {0x00, 0x4f}, {0x02, 0x01},
                {0x00, 0xf5}, {0x00, 0x5f}, {0x0a, 0x01}, {0x02, 0x01},
                {0x00, 0xff}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xf6},
                {0x00, 0x6f}, {0x02, 0x01}, {0x00, 0xf7}, {0x00, 0x7f},
                {0x0c, 0x01}, {0x06, 0x01}, {0x02, 0x01}, {0x00, 0x8f},
                {0x02, 0x01}, {0x00, 0xf8}, {0x00, 0xf9}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x9f}, {0x00, 0xfa}, {0x00, 0xaf},
                {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xfb},
                {0x00, 0xbf}, {0x02, 0x01}, {0x00, 0xfc}, {0x00, 0xcf},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xfd}, {0x00, 0xdf},
                {0x02, 0x01}, {0x00, 0xfe}, {0x00, 0xef},
            },
            new byte[,] // 24
            {
                {0x3c, 0x01}, {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x00}, {0x00, 0x10}, {0x02, 0x01}, {0x00, 0x01},
                {0x00, 0x11}, {0x0e, 0x01}, {0x06, 0x01}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x20}, {0x00, 0x02}, {0x00, 0x21},
                {0x02, 0x01}, {0x00, 0x12}, {0x02, 0x01}, {0x00, 0x22},
                {0x02, 0x01}, {0x00, 0x30}, {0x00, 0x03}, {0x0e, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x31}, {0x00, 0x13},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x32}, {0x00, 0x23},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x40}, {0x00, 0x04},
                {0x00, 0x41}, {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x14}, {0x00, 0x33}, {0x02, 0x01}, {0x00, 0x42},
                {0x00, 0x24}, {0x06, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x43}, {0x00, 0x34}, {0x00, 0x51}, {0x06, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x50}, {0x00, 0x05},
                {0x00, 0x15}, {0x02, 0x01}, {0x00, 0x52}, {0x00, 0x25},
                {0xfa, 0x01}, {0x62, 0x01}, {0x22, 0x01}, {0x12, 0x01},
                {0x0a, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x44},
                {0x00, 0x53}, {0x02, 0x01}, {0x00, 0x35}, {0x02, 0x01},
                {0x00, 0x60}, {0x00, 0x06}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x61}, {0x00, 0x16}, {0x02, 0x01}, {0x00, 0x62},
                {0x00, 0x26}, {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x54}, {0x00, 0x45}, {0x02, 0x01}, {0x00, 0x63},
                {0x00, 0x36}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x71},
                {0x00, 0x55}, {0x02, 0x01}, {0x00, 0x64}, {0x00, 0x46},
                {0x20, 0x01}, {0x0e, 0x01}, {0x06, 0x01}, {0x02, 0x01},
                {0x00, 0x72}, {0x02, 0x01}, {0x00, 0x27}, {0x00, 0x37},
                {0x02, 0x01}, {0x00, 0x73}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x70}, {0x00, 0x07}, {0x00, 0x17}, {0x0a, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x65}, {0x00, 0x56},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x80}, {0x00, 0x08},
                {0x00, 0x81}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x74},
                {0x00, 0x47}, {0x02, 0x01}, {0x00, 0x18}, {0x00, 0x82},
                {0x10, 0x01}, {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x28}, {0x00, 0x66}, {0x02, 0x01}, {0x00, 0x83},
                {0x00, 0x38}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x75},
                {0x00, 0x57}, {0x02, 0x01}, {0x00, 0x84}, {0x00, 0x48},
                {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x91},
                {0x00, 0x19}, {0x02, 0x01}, {0x00, 0x92}, {0x00, 0x76},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x67}, {0x00, 0x29},
                {0x02, 0x01}, {0x00, 0x85}, {0x00, 0x58}, {0x5c, 0x01},
                {0x22, 0x01}, {0x10, 0x01}, {0x08, 0x01}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x93}, {0x00, 0x39}, {0x02, 0x01},
                {0x00, 0x94}, {0x00, 0x49}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x77}, {0x00, 0x86}, {0x02, 0x01}, {0x00, 0x68},
                {0x00, 0xa1}, {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0xa2}, {0x00, 0x2a}, {0x02, 0x01}, {0x00, 0x95},
                {0x00, 0x59}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xa3},
                {0x00, 0x3a}, {0x02, 0x01}, {0x00, 0x87}, {0x02, 0x01},
                {0x00, 0x78}, {0x00, 0x4a}, {0x16, 0x01}, {0x0c, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xa4}, {0x00, 0x96},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x69}, {0x00, 0xb1},
                {0x02, 0x01}, {0x00, 0x1b}, {0x00, 0xa5}, {0x06, 0x01},
                {0x02, 0x01}, {0x00, 0xb2}, {0x02, 0x01}, {0x00, 0x5a},
                {0x00, 0x2b}, {0x02, 0x01}, {0x00, 0x88}, {0x00, 0xb3},
                {0x10, 0x01}, {0x0a, 0x01}, {0x06, 0x01}, {0x02, 0x01},
                {0x00, 0x90}, {0x02, 0x01}, {0x00, 0x09}, {0x00, 0xa0},
                {0x02, 0x01}, {0x00, 0x97}, {0x00, 0x79}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0xa6}, {0x00, 0x6a}, {0x00, 0xb4},
                {0x0c, 0x01}, {0x06, 0x01}, {0x02, 0x01}, {0x00, 0x1a},
                {0x02, 0x01}, {0x00, 0x0a}, {0x00, 0xb0}, {0x02, 0x01},
                {0x00, 0x3b}, {0x02, 0x01}, {0x00, 0x0b}, {0x00, 0xc0},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x4b}, {0x00, 0xc1},
                {0x02, 0x01}, {0x00, 0x98}, {0x00, 0x89}, {0x43, 0x01},
                {0x22, 0x01}, {0x10, 0x01}, {0x08, 0x01}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x1c}, {0x00, 0xb5}, {0x02, 0x01},
                {0x00, 0x5b}, {0x00, 0xc2}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x2c}, {0x00, 0xa7}, {0x02, 0x01}, {0x00, 0x7a},
                {0x00, 0xc3}, {0x0a, 0x01}, {0x06, 0x01}, {0x02, 0x01},
                {0x00, 0x3c}, {0x02, 0x01}, {0x00, 0x0c}, {0x00, 0xd0},
                {0x02, 0x01}, {0x00, 0xb6}, {0x00, 0x6b}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0xc4}, {0x00, 0x4c}, {0x02, 0x01},
                {0x00, 0x99}, {0x00, 0xa8}, {0x10, 0x01}, {0x08, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x8a}, {0x00, 0xc5},
                {0x02, 0x01}, {0x00, 0x5c}, {0x00, 0xd1}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0xb7}, {0x00, 0x7b}, {0x02, 0x01},
                {0x00, 0x1d}, {0x00, 0xd2}, {0x09, 0x01}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x2d}, {0x00, 0xd3}, {0x02, 0x01},
                {0x00, 0x3d}, {0x00, 0xc6}, {0x55, 0xfa}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x6c}, {0x00, 0xa9}, {0x02, 0x01},
                {0x00, 0x9a}, {0x00, 0xd4}, {0x20, 0x01}, {0x10, 0x01},
                {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xb8},
                {0x00, 0x8b}, {0x02, 0x01}, {0x00, 0x4d}, {0x00, 0xc7},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x7c}, {0x00, 0xd5},
                {0x02, 0x01}, {0x00, 0x5d}, {0x00, 0xe1}, {0x08, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x1e}, {0x00, 0xe2},
                {0x02, 0x01}, {0x00, 0xaa}, {0x00, 0xb9}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x9b}, {0x00, 0xe3}, {0x02, 0x01},
                {0x00, 0xd6}, {0x00, 0x6d}, {0x14, 0x01}, {0x0a, 0x01},
                {0x06, 0x01}, {0x02, 0x01}, {0x00, 0x3e}, {0x02, 0x01},
                {0x00, 0x2e}, {0x00, 0x4e}, {0x02, 0x01}, {0x00, 0xc8},
                {0x00, 0x8c}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xe4},
                {0x00, 0xd7}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x7d},
                {0x00, 0xab}, {0x00, 0xe5}, {0x0a, 0x01}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0xba}, {0x00, 0x5e}, {0x02, 0x01},
                {0x00, 0xc9}, {0x02, 0x01}, {0x00, 0x9c}, {0x00, 0x6e},
                {0x08, 0x01}, {0x02, 0x01}, {0x00, 0xe6}, {0x02, 0x01},
                {0x00, 0x0d}, {0x02, 0x01}, {0x00, 0xe0}, {0x00, 0x0e},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xd8}, {0x00, 0x8d},
                {0x02, 0x01}, {0x00, 0xbb}, {0x00, 0xca}, {0x4a, 0x01},
                {0x02, 0x01}, {0x00, 0xff}, {0x40, 0x01}, {0x3a, 0x01},
                {0x20, 0x01}, {0x10, 0x01}, {0x08, 0x01}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0xac}, {0x00, 0xe7}, {0x02, 0x01},
                {0x00, 0x7e}, {0x00, 0xd9}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x9d}, {0x00, 0xe8}, {0x02, 0x01}, {0x00, 0x8e},
                {0x00, 0xcb}, {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0xbc}, {0x00, 0xda}, {0x02, 0x01}, {0x00, 0xad},
                {0x00, 0xe9}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x9e},
                {0x00, 0xcc}, {0x02, 0x01}, {0x00, 0xdb}, {0x00, 0xbd},
                {0x10, 0x01}, {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0xea}, {0x00, 0xae}, {0x02, 0x01}, {0x00, 0xdc},
                {0x00, 0xcd}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xeb},
                {0x00, 0xbe}, {0x02, 0x01}, {0x00, 0xdd}, {0x00, 0xec},
                {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xce},
                {0x00, 0xed}, {0x02, 0x01}, {0x00, 0xde}, {0x00, 0xee},
                {0x00, 0x0f}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xf0},
                {0x00, 0x1f}, {0x00, 0xf1}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0xf2}, {0x00, 0x2f}, {0x02, 0x01}, {0x00, 0xf3},
                {0x00, 0x3f}, {0x12, 0x01}, {0x08, 0x01}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0xf4}, {0x00, 0x4f}, {0x02, 0x01},
                {0x00, 0xf5}, {0x00, 0x5f}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0xf6}, {0x00, 0x6f}, {0x02, 0x01}, {0x00, 0xf7},
                {0x02, 0x01}, {0x00, 0x7f}, {0x00, 0x8f}, {0x0a, 0x01},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xf8}, {0x00, 0xf9},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x9f}, {0x00, 0xaf},
                {0x00, 0xfa}, {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0xfb}, {0x00, 0xbf}, {0x02, 0x01}, {0x00, 0xfc},
                {0x00, 0xcf}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0xfd},
                {0x00, 0xdf}, {0x02, 0x01}, {0x00, 0xfe}, {0x00, 0xef},
            },
            new byte[,] // 32
            {
                {0x02, 0x01}, {0x00, 0x00}, {0x08, 0x01}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x08}, {0x00, 0x04}, {0x02, 0x01},
                {0x00, 0x01}, {0x00, 0x02}, {0x08, 0x01}, {0x04, 0x01},
                {0x02, 0x01}, {0x00, 0x0c}, {0x00, 0x0a}, {0x02, 0x01},
                {0x00, 0x03}, {0x00, 0x06}, {0x06, 0x01}, {0x02, 0x01},
                {0x00, 0x09}, {0x02, 0x01}, {0x00, 0x05}, {0x00, 0x07},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x0e}, {0x00, 0x0d},
                {0x02, 0x01}, {0x00, 0x0f}, {0x00, 0x0b},
            },
            new byte[,] // 33
            {
                {0x10, 0x01}, {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01},
                {0x00, 0x00}, {0x00, 0x01}, {0x02, 0x01}, {0x00, 0x02},
                {0x00, 0x03}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x04},
                {0x00, 0x05}, {0x02, 0x01}, {0x00, 0x06}, {0x00, 0x07},
                {0x08, 0x01}, {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x08},
                {0x00, 0x09}, {0x02, 0x01}, {0x00, 0x0a}, {0x00, 0x0b},
                {0x04, 0x01}, {0x02, 0x01}, {0x00, 0x0c}, {0x00, 0x0d},
                {0x02, 0x01}, {0x00, 0x0e}, {0x00, 0x0f},
            }
        };

        #endregion

        static readonly float[] _floatLookup;

        static Huffman()
        {
            _floatLookup = new float[8207];
            for (int i = 0; i < 8207; i++)
            {
                _floatLookup[i] = (float)Math.Pow(i, 4.0 / 3);
            }
        }

        static HuffmanListNode[] _llCache = new HuffmanListNode[_codeTables.Length];
        static int[] _llCacheMaxBits = new int[_codeTables.Length];

        static readonly int[] LIN_BITS = { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 2, 3, 4, 6, 8, 10, 13, 4, 5, 6, 7, 8, 9, 11, 13 };

        internal static void Decode(BitReservoir br, int table, out float x, out float y)
        {
            if (table == 0 || table == 4 || table == 14)
            {
                x = y = 0;
            }
            else
            {
                var val = DecodeSymbol(br, table);

                var ix = val >> 4;
                var iy = val & 15;

                int linBits = LIN_BITS[table];
                if (linBits > 0 && ix == 15) ix += br.GetBits(linBits);
                if (ix != 0 && br.Get1Bit() != 0)
                {
                    x = -_floatLookup[ix];
                }
                else
                {
                    x = _floatLookup[ix];
                }

                if (linBits > 0 && iy == 15) iy += br.GetBits(linBits);
                if (iy != 0 && br.Get1Bit() != 0)
                {
                    y = -_floatLookup[iy];
                }
                else
                {
                    y = _floatLookup[iy];
                }
            }
        }

        internal static void Decode(BitReservoir br, int table, out float x, out float y, out float v, out float w)
        {
            var val = DecodeSymbol(br, table);

            v = w = x = y = 0;

            if ((val & 0x8) != 0)
            {
                if (br.Get1Bit() == 1)
                {
                    v = -_floatLookup[1];
                }
                else
                {
                    v = _floatLookup[1];
                }
            }

            if ((val & 0x4) != 0)
            {
                if (br.Get1Bit() == 1)
                {
                    w = -_floatLookup[1];
                }
                else
                {
                    w = _floatLookup[1];
                }
            }

            if ((val & 0x2) != 0)
            {
                if (br.Get1Bit() == 1)
                {
                    x = -_floatLookup[1];
                }
                else
                {
                    x = _floatLookup[1];
                }
            }

            if ((val & 0x1) != 0)
            {
                if (br.Get1Bit() == 1)
                {
                    y = -_floatLookup[1];
                }
                else
                {
                    y = _floatLookup[1];
                }
            }
        }

        // In C#, bit operations are faster than the tree traversal the spec is written for.
        static byte DecodeSymbol(BitReservoir br, int table)
        {
            // get the huffman node for decoding
            int maxBits;
            var node = GetNode(table, out maxBits);

            // get some bits to work with
            int readBits;
            int bits = br.TryPeekBits(maxBits, out readBits);
            if (readBits < maxBits)
            {
                bits <<= maxBits - readBits;
            }

            // try to find the correct node
            while (node != null && node.Length <= readBits)
            {
                if ((bits & node.Mask) == node.Bits)
                {
                    // found it!  Advance the read counter
                    br.SkipBits(node.Length);
                    break;
                }
                node = node.Next;
            }

            // apply the value
            if (node != null && node.Length <= readBits)
            {
                return node.Value;
            }
            else
            {
                // should we advance the reader????  need to check the spec
                return 0;
            }
        }

        static HuffmanListNode GetNode(int table, out int maxBits)
        {
            var realIdx = table;
            if (realIdx > 16)
            {
                // these are "special"
                if (realIdx > 31)
                {
                    // last two entries in the table
                    realIdx -= 17;
                }
                else if (realIdx >= 24)
                {
                    // third last entry in the table
                    realIdx = 14;
                }
                else
                {
                    // fourth last entry in the table
                    realIdx = 13;
                }
            }
            else
            {
                if (realIdx > 13) --realIdx;
                if (realIdx > 3) --realIdx;
                --realIdx;
            }

            if (_llCache[realIdx] == null)
            {
                _llCache[realIdx] = InitTable(_codeTables[realIdx], out maxBits);
                _llCacheMaxBits[realIdx] = maxBits;
            }
            else
            {
                maxBits = _llCacheMaxBits[realIdx];
            }

            return _llCache[realIdx];
        }

        static HuffmanListNode InitTable(byte[,] tree, out int maxBits)
        {
            var values = new List<byte>();
            var lengths = new List<int>();
            var codes = new List<int>();

            var treeLen = tree.GetLength(0);

            for (int i = 0; i < treeLen; i++)
            {
                if (tree[i, 0] == 0)
                {
                    var bits = 0;
                    var len = 0;
                    var idx = i;
                    int bit;
                    do
                    {
                        idx = FindPreviousNode(tree, idx, out bit);
                        bits |= bit << len++;
                    } while (idx > 0);

                    values.Add(tree[i, 1]);
                    lengths.Add(len);
                    codes.Add(bits);
                }
            }

            return BuildLinkedList(values, lengths, codes, out maxBits);
        }

        static int FindPreviousNode(byte[,] tree, int idx, out int bit)
        {
            // look for a preceding value that matches
            for (int i = idx - 1; i >= 0; i--)
            {
                // if the "0" node is 0, it's a leaf... ignore it
                if (tree[i, 0] != 0)
                {
                    // check both nodes
                    for (int j = 0; j < 2; j++)
                    {
                        // if we've found the correct one...
                        if (i + tree[i, j] == idx)
                        {
                            // ... check whether it was a continuation
                            if (tree[i, j] >= 250)
                            {
                                // if so, find it's parent and return that...
                                var temp = FindPreviousNode(tree, i, out bit);
                                if (bit != j) throw new InvalidOperationException();
                                return temp;
                            }
                            // otherwise, return the bit and the index
                            bit = j;
                            return i;
                        }
                    }
                }
            }

            throw new InvalidOperationException();
        }

        static HuffmanListNode BuildLinkedList(List<byte> values, List<int> lengthList, List<int> codeList, out int maxBits)
        {
            var list = new HuffmanListNode[lengthList.Count];

            maxBits = lengthList.Max();

            for (int i = 0; i < list.Length; i++)
            {
                var shift = maxBits - lengthList[i];
                list[i] = new HuffmanListNode
                {
                    Value = values[i],
                    Length = lengthList[i],
                    Bits = codeList[i] << shift,
                    Mask = ((1 << lengthList[i]) - 1) << shift,
                };
            }

            // we don't care about equal-length entries (in fact, they should already be in the "correct" order)
            Array.Sort(list, (i1, i2) => i1.Length - i2.Length);

            for (int i = 1; i < list.Length && list[i].Length < 99999; i++)
            {
                list[i - 1].Next = list[i];
            }

            return list[0];
        }

        class HuffmanListNode
        {
            internal byte Value;

            internal int Length;
            internal int Bits;
            internal int Mask;

            internal HuffmanListNode Next;
        }
    }
}

// ---- Decoder/ID3Frame.cs ----
namespace NLayer.Decoder
{
    class ID3Frame : FrameBase
    {
        internal static ID3Frame TrySync(uint syncMark)
        {
            if ((syncMark & 0xFFFFFF00U) == 0x49443300)
            {
                return new ID3Frame { _version = 2 };
            }

            if ((syncMark & 0xFFFFFF00U) == 0x54414700)
            {
                if ((syncMark & 0xFF) == 0x2B)
                {
                    return new ID3Frame { _version = 1 };
                }
                else
                {
                    return new ID3Frame { _version = 0 };
                }
            }

            return null;
        }

        int _version;

        ID3Frame()
        {

        }

        protected override int Validate()
        {
            switch (_version)
            {
                case 2:
                    // v2, yay!
                    var buf = new byte[7];
                    if (Read(3, buf) == 7)
                    {
                        byte flagsMask;
                        switch (buf[0])
                        {
                            case 2:
                                flagsMask = 0x3F;
                                break;
                            case 3:
                                flagsMask = 0x1F;
                                break;
                            case 4:
                                flagsMask = 0x0F;
                                break;
                            default:
                                return -1;
                        }

                        // ignore the flags (we don't need them for the validation)

                        // get the size (7 bits per byte [MSB cleared])
                        var size = (buf[3] << 21)
                                 | (buf[4] << 14)
                                 | (buf[5] << 7)
                                 | (buf[6]);

                        // finally, check to make sure that all the right bits are cleared
                        if (!(((buf[2] & flagsMask) | (buf[3] & 0x80) | (buf[4] & 0x80) | (buf[5] & 0x80) | (buf[6] & 0x80)) != 0 || buf[1] == 0xFF))
                        {
                            return size + 10;   // don't forget the sync, flag & size bytes!
                        }
                    }
                    break;
                case 1:
                    return 227 + 128;
                case 0:
                    return 128;
            }

            return -1;
        }

        internal override void Parse()
        {
            // assume we have to process it now or else...  we can still read the whole frame, so no biggie
            switch (_version)
            {
                case 2:
                    ParseV2();
                    break;
                case 1:
                    ParseV1Enh();
                    break;
                case 0:
                    ParseV1(3);
                    break;
            }
        }

        void ParseV1(int offset)
        {
            //var buffer = new byte[125];
            //if (Read(offset, buffer) == 125)
            //{
            //    // v1 tags use ASCII encoding... For now we'll use the built-in encoding, but for Win8 we'll have to build our own.
            //    var encoding = Encoding.ASCII;
            //
            //    // title (30)
            //    Title = encoding.GetString(buffer, 0, 30);
            //
            //    // artist (30)
            //    Artist = encoding.GetString(buffer, 30, 30);
            //
            //    // album (30)
            //    Album = encoding.GetString(buffer, 60, 30);
            //
            //    // year (4)
            //    Year = encoding.GetString(buffer, 90, 30);
            //
            //    // comment (30)*
            //    Comment = encoding.GetString(buffer, 94, 30);
            //
            //    if (buffer[122] == 0)
            //    {
            //        // track (1)*
            //        Track = (int)buffer[123];
            //    }
            //
            //    // genre (1)
            //    // ignore for now
            //
            //    // * if byte 29 of comment is 0, track is byte 30.  Otherwise, track is unknown.
            //}
        }

        void ParseV1Enh()
        {
            ParseV1(230);

            //var buffer = new byte[223];
            //if (Read(4, buffer) == 223)
            //{
            //    // v1 tags use ASCII encoding... For now we'll use the built-in encoding, but for Win8 we'll have to build our own.
            //    var encoding = Encoding.ASCII;
            //
            //    // title (60)
            //    Title += encoding.GetString(buffer, 0, 60);
            //
            //    // artist (60)
            //    Artist += encoding.GetString(buffer, 60, 60);
            //
            //    // album (60)
            //    Album += encoding.GetString(buffer, 120, 60);
            //
            //    // speed (1)
            //    //var speed = buffer[180];
            //
            //    // genre (30)
            //    Genre = encoding.GetString(buffer, 181, 30);
            //
            //    // start-time (6)
            //    // 211
            //
            //    // end-time (6)
            //    // 217
            //}
        }

        int _encoderDelay = -1;
        int _encoderPadding = -1;
        bool _v2Parsed;

        void ParseV2()
        {
            _v2Parsed = true;
            _encoderDelay = 0;
            _encoderPadding = 0;

            // Read version byte to determine frame size encoding
            var header = new byte[7];
            if (Read(3, header) != 7) return;

            int majorVersion = header[0];
            if (majorVersion != 3 && majorVersion != 4) return;

            // Tag content size (syncsafe integer, 7 bits per byte)
            int tagSize = (header[3] << 21) | (header[4] << 14) | (header[5] << 7) | header[6];

            // Walk ID3v2 frames looking for TXXX "iTunSMPB"
            int pos = 10; // skip 10-byte tag header
            var frameBuf = new byte[10];
            while (pos < tagSize + 10)
            {
                if (Read(pos, frameBuf, 0, 10) < 10) break;

                // Frame ID: 4 ASCII bytes; null means padding, stop
                if (frameBuf[0] == 0) break;

                // Frame size: plain 32-bit in v2.3, syncsafe in v2.4
                int frameSize;
                if (majorVersion == 4)
                    frameSize = (frameBuf[4] << 21) | (frameBuf[5] << 14) | (frameBuf[6] << 7) | frameBuf[7];
                else
                    frameSize = (frameBuf[4] << 24) | (frameBuf[5] << 16) | (frameBuf[6] << 8) | frameBuf[7];

                if (frameSize <= 0) break;

                bool isTxxx = frameBuf[0] == 'T' && frameBuf[1] == 'X' && frameBuf[2] == 'X' && frameBuf[3] == 'X';
                if (isTxxx && frameSize < 4096)
                {
                    var data = new byte[frameSize];
                    if (Read(pos + 10, data, 0, frameSize) == frameSize)
                        TryParseITunSMPB(data, frameSize);
                }

                if (_encoderDelay > 0 || _encoderPadding > 0) break; // found it, stop scanning

                pos += 10 + frameSize;
            }
        }

        void TryParseITunSMPB(byte[] data, int length)
        {
            if (length < 2) return;
            int enc = data[0];

            // Decode entire frame content (description + NUL + value) as a string
            string fullText;
            try
            {
                Encoding encoding = (enc == 1 || enc == 2) ? Encoding.Unicode : Encoding.UTF8;
                fullText = encoding.GetString(data, 1, length - 1);
            }
            catch { return; }

            // Strip leading BOM if present
            if (fullText.Length > 0 && fullText[0] == '\uFEFF')
                fullText = fullText.Substring(1);

            // Split on the NUL separator between description and value
            int nullIdx = fullText.IndexOf('\0');
            if (nullIdx < 0) return;

            string desc = fullText.Substring(0, nullIdx);
            if (desc != "iTunSMPB") return;

            // Value: " 00000000 DELAY PADDING SAMPLECOUNT ..."
            // UTF-16 frames carry a BOM before both the description and the value; strip it here too.
            string value = fullText.Substring(nullIdx + 1).Trim('\0');
            if (value.Length > 0 && value[0] == '\uFEFF')
                value = value.Substring(1);
            var parts = value.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3) return;

            int delay, padding;
            if (int.TryParse(parts[1], System.Globalization.NumberStyles.HexNumber, null, out delay) &&
                int.TryParse(parts[2], System.Globalization.NumberStyles.HexNumber, null, out padding))
            {
                _encoderDelay = delay;
                _encoderPadding = padding;
            }
        }

        internal void ParseEagerIfNeeded()
        {
            if (_version == 2 && !_v2Parsed) ParseV2();
        }

        internal int EncoderDelay
        {
            get { return _encoderDelay < 0 ? 0 : _encoderDelay; }
        }

        internal int EncoderPadding
        {
            get { return _encoderPadding < 0 ? 0 : _encoderPadding; }
        }

        internal int Version
        {
            get
            {
                if (_version == 0) return 1;
                return _version;
            }
        }

        //internal string Title { get; private set; }
        //internal string Artist { get; private set; }
        //internal string Album { get; private set; }
        //internal string Year { get; private set; }
        //internal string Comment { get; private set; }
        //internal int Track { get; private set; }
        //internal string Genre { get; private set; }
        // speed
        //public TimeSpan StartTime { get; private set; }
        //public TimeSpan EndTime { get; private set; }

        internal void Merge(ID3Frame newFrame)
        {
            // just save off the frame for parsing later
        }
    }
}

// ---- Decoder/LayerDecoderBase.cs ----
namespace NLayer.Decoder
{
    abstract class LayerDecoderBase
    {
        protected const int SBLIMIT = 32;

        const float INV_SQRT_2 = 7.071067811865474617150084668537e-01f;

        #region Tables

        static float[] DEWINDOW_TABLE = {
                                         0.000000000f, -0.000015259f, -0.000015259f, -0.000015259f,
                                        -0.000015259f, -0.000015259f, -0.000015259f, -0.000030518f,
                                        -0.000030518f, -0.000030518f, -0.000030518f, -0.000045776f,
                                        -0.000045776f, -0.000061035f, -0.000061035f, -0.000076294f,
                                        -0.000076294f, -0.000091553f, -0.000106812f, -0.000106812f,
                                        -0.000122070f, -0.000137329f, -0.000152588f, -0.000167847f,
                                        -0.000198364f, -0.000213623f, -0.000244141f, -0.000259399f,
                                        -0.000289917f, -0.000320435f, -0.000366211f, -0.000396729f,
                                        -0.000442505f, -0.000473022f, -0.000534058f, -0.000579834f,
                                        -0.000625610f, -0.000686646f, -0.000747681f, -0.000808716f,
                                        -0.000885010f, -0.000961304f, -0.001037598f, -0.001113892f,
                                        -0.001205444f, -0.001296997f, -0.001388550f, -0.001480103f,
                                        -0.001586914f, -0.001693726f, -0.001785278f, -0.001907349f,
                                        -0.002014160f, -0.002120972f, -0.002243042f, -0.002349854f,
                                        -0.002456665f, -0.002578735f, -0.002685547f, -0.002792358f,
                                        -0.002899170f, -0.002990723f, -0.003082275f, -0.003173828f,
                                         0.003250122f,  0.003326416f,  0.003387451f,  0.003433228f,
                                         0.003463745f,  0.003479004f,  0.003479004f,  0.003463745f,
                                         0.003417969f,  0.003372192f,  0.003280640f,  0.003173828f,
                                         0.003051758f,  0.002883911f,  0.002700806f,  0.002487183f,
                                         0.002227783f,  0.001937866f,  0.001617432f,  0.001266479f,
                                         0.000869751f,  0.000442505f, -0.000030518f, -0.000549316f,
                                        -0.001098633f, -0.001693726f, -0.002334595f, -0.003005981f,
                                        -0.003723145f, -0.004486084f, -0.005294800f, -0.006118774f,
                                        -0.007003784f, -0.007919312f, -0.008865356f, -0.009841919f,
                                        -0.010848999f, -0.011886597f, -0.012939453f, -0.014022827f,
                                        -0.015121460f, -0.016235352f, -0.017349243f, -0.018463135f,
                                        -0.019577026f, -0.020690918f, -0.021789551f, -0.022857666f,
                                        -0.023910522f, -0.024932861f, -0.025909424f, -0.026840210f,
                                        -0.027725220f, -0.028533936f, -0.029281616f, -0.029937744f,
                                        -0.030532837f, -0.031005859f, -0.031387329f, -0.031661987f,
                                        -0.031814575f, -0.031845093f, -0.031738281f, -0.031478882f,
                                         0.031082153f,  0.030517578f,  0.029785156f,  0.028884888f,
                                         0.027801514f,  0.026535034f,  0.025085449f,  0.023422241f,
                                         0.021575928f,  0.019531250f,  0.017257690f,  0.014801025f,
                                         0.012115479f,  0.009231567f,  0.006134033f,  0.002822876f,
                                        -0.000686646f, -0.004394531f, -0.008316040f, -0.012420654f,
                                        -0.016708374f, -0.021179199f, -0.025817871f, -0.030609131f,
                                        -0.035552979f, -0.040634155f, -0.045837402f, -0.051132202f,
                                        -0.056533813f, -0.061996460f, -0.067520142f, -0.073059082f,
                                        -0.078628540f, -0.084182739f, -0.089706421f, -0.095169067f,
                                        -0.100540161f, -0.105819702f, -0.110946655f, -0.115921021f,
                                        -0.120697021f, -0.125259399f, -0.129562378f, -0.133590698f,
                                        -0.137298584f, -0.140670776f, -0.143676758f, -0.146255493f,
                                        -0.148422241f, -0.150115967f, -0.151306152f, -0.151962280f,
                                        -0.152069092f, -0.151596069f, -0.150497437f, -0.148773193f,
                                        -0.146362305f, -0.143264771f, -0.139450073f, -0.134887695f,
                                        -0.129577637f, -0.123474121f, -0.116577148f, -0.108856201f,
                                         0.100311279f,  0.090927124f,  0.080688477f,  0.069595337f,
                                         0.057617187f,  0.044784546f,  0.031082153f,  0.016510010f,
                                         0.001068115f, -0.015228271f, -0.032379150f, -0.050354004f,
                                        -0.069168091f, -0.088775635f, -0.109161377f, -0.130310059f,
                                        -0.152206421f, -0.174789429f, -0.198059082f, -0.221984863f,
                                        -0.246505737f, -0.271591187f, -0.297210693f, -0.323318481f,
                                        -0.349868774f, -0.376800537f, -0.404083252f, -0.431655884f,
                                        -0.459472656f, -0.487472534f, -0.515609741f, -0.543823242f,
                                        -0.572036743f, -0.600219727f, -0.628295898f, -0.656219482f,
                                        -0.683914185f, -0.711318970f, -0.738372803f, -0.765029907f,
                                        -0.791213989f, -0.816864014f, -0.841949463f, -0.866363525f,
                                        -0.890090942f, -0.913055420f, -0.935195923f, -0.956481934f,
                                        -0.976852417f, -0.996246338f, -1.014617920f, -1.031936646f,
                                        -1.048156738f, -1.063217163f, -1.077117920f, -1.089782715f,
                                        -1.101211548f, -1.111373901f, -1.120223999f, -1.127746582f,
                                        -1.133926392f, -1.138763428f, -1.142211914f, -1.144287109f,
                                         1.144989014f,  1.144287109f,  1.142211914f,  1.138763428f,
                                         1.133926392f,  1.127746582f,  1.120223999f,  1.111373901f,
                                         1.101211548f,  1.089782715f,  1.077117920f,  1.063217163f,
                                         1.048156738f,  1.031936646f,  1.014617920f,  0.996246338f,
                                         0.976852417f,  0.956481934f,  0.935195923f,  0.913055420f,
                                         0.890090942f,  0.866363525f,  0.841949463f,  0.816864014f,
                                         0.791213989f,  0.765029907f,  0.738372803f,  0.711318970f,
                                         0.683914185f,  0.656219482f,  0.628295898f,  0.600219727f,
                                         0.572036743f,  0.543823242f,  0.515609741f,  0.487472534f,
                                         0.459472656f,  0.431655884f,  0.404083252f,  0.376800537f,
                                         0.349868774f,  0.323318481f,  0.297210693f,  0.271591187f,
                                         0.246505737f,  0.221984863f,  0.198059082f,  0.174789429f,
                                         0.152206421f,  0.130310059f,  0.109161377f,  0.088775635f,
                                         0.069168091f,  0.050354004f,  0.032379150f,  0.015228271f,
                                        -0.001068115f, -0.016510010f, -0.031082153f, -0.044784546f,
                                        -0.057617187f, -0.069595337f, -0.080688477f, -0.090927124f,
                                         0.100311279f,  0.108856201f,  0.116577148f,  0.123474121f,
                                         0.129577637f,  0.134887695f,  0.139450073f,  0.143264771f,
                                         0.146362305f,  0.148773193f,  0.150497437f,  0.151596069f,
                                         0.152069092f,  0.151962280f,  0.151306152f,  0.150115967f,
                                         0.148422241f,  0.146255493f,  0.143676758f,  0.140670776f,
                                         0.137298584f,  0.133590698f,  0.129562378f,  0.125259399f,
                                         0.120697021f,  0.115921021f,  0.110946655f,  0.105819702f,
                                         0.100540161f,  0.095169067f,  0.089706421f,  0.084182739f,
                                         0.078628540f,  0.073059082f,  0.067520142f,  0.061996460f,
                                         0.056533813f,  0.051132202f,  0.045837402f,  0.040634155f,
                                         0.035552979f,  0.030609131f,  0.025817871f,  0.021179199f,
                                         0.016708374f,  0.012420654f,  0.008316040f,  0.004394531f,
                                         0.000686646f, -0.002822876f, -0.006134033f, -0.009231567f,
                                        -0.012115479f, -0.014801025f, -0.017257690f, -0.019531250f,
                                        -0.021575928f, -0.023422241f, -0.025085449f, -0.026535034f,
                                        -0.027801514f, -0.028884888f, -0.029785156f, -0.030517578f,
                                         0.031082153f,  0.031478882f,  0.031738281f,  0.031845093f,
                                         0.031814575f,  0.031661987f,  0.031387329f,  0.031005859f,
                                         0.030532837f,  0.029937744f,  0.029281616f,  0.028533936f,
                                         0.027725220f,  0.026840210f,  0.025909424f,  0.024932861f,
                                         0.023910522f,  0.022857666f,  0.021789551f,  0.020690918f,
                                         0.019577026f,  0.018463135f,  0.017349243f,  0.016235352f,
                                         0.015121460f,  0.014022827f,  0.012939453f,  0.011886597f,
                                         0.010848999f,  0.009841919f,  0.008865356f,  0.007919312f,
                                         0.007003784f,  0.006118774f,  0.005294800f,  0.004486084f,
                                         0.003723145f,  0.003005981f,  0.002334595f,  0.001693726f,
                                         0.001098633f,  0.000549316f,  0.000030518f, -0.000442505f,
                                        -0.000869751f, -0.001266479f, -0.001617432f, -0.001937866f,
                                        -0.002227783f, -0.002487183f, -0.002700806f, -0.002883911f,
                                        -0.003051758f, -0.003173828f, -0.003280640f, -0.003372192f,
                                        -0.003417969f, -0.003463745f, -0.003479004f, -0.003479004f,
                                        -0.003463745f, -0.003433228f, -0.003387451f, -0.003326416f,
                                         0.003250122f,  0.003173828f,  0.003082275f,  0.002990723f,
                                         0.002899170f,  0.002792358f,  0.002685547f,  0.002578735f,
                                         0.002456665f,  0.002349854f,  0.002243042f,  0.002120972f,
                                         0.002014160f,  0.001907349f,  0.001785278f,  0.001693726f,
                                         0.001586914f,  0.001480103f,  0.001388550f,  0.001296997f,
                                         0.001205444f,  0.001113892f,  0.001037598f,  0.000961304f,
                                         0.000885010f,  0.000808716f,  0.000747681f,  0.000686646f,
                                         0.000625610f,  0.000579834f,  0.000534058f,  0.000473022f,
                                         0.000442505f,  0.000396729f,  0.000366211f,  0.000320435f,
                                         0.000289917f,  0.000259399f,  0.000244141f,  0.000213623f,
                                         0.000198364f,  0.000167847f,  0.000152588f,  0.000137329f,
                                         0.000122070f,  0.000106812f,  0.000106812f,  0.000091553f,
                                         0.000076294f,  0.000076294f,  0.000061035f,  0.000061035f,
                                         0.000045776f,  0.000045776f,  0.000030518f,  0.000030518f,
                                         0.000030518f,  0.000030518f,  0.000015259f,  0.000015259f,
                                         0.000015259f,  0.000015259f,  0.000015259f,  0.000015259f
                                        };

        static float[] SYNTH_COS64_TABLE = {
                                           5.0060299823519627260e-01f, 5.0241928618815567820e-01f, 5.0547095989754364798e-01f, 5.0979557910415917998e-01f,
                                           5.1544730992262455249e-01f, 5.2249861493968885462e-01f, 5.3104259108978413284e-01f, 5.4119610014619701222e-01f,
                                           5.5310389603444454210e-01f, 5.6694403481635768927e-01f, 5.8293496820613388554e-01f, 6.0134488693504528634e-01f,
                                           6.2250412303566482475e-01f, 6.4682178335999007679e-01f, 6.7480834145500567800e-01f, 7.0710678118654746172e-01f,
                                           7.4453627100229857749e-01f, 7.8815462345125020249e-01f, 8.3934964541552681272e-01f, 8.9997622313641556513e-01f,
                                           9.7256823786196078263e-01f, 1.0606776859903470633e+00f, 1.1694399334328846596e+00f, 1.3065629648763763537e+00f,
                                           1.4841646163141661852e+00f, 1.7224470982383341955e+00f, 2.0577810099534108446e+00f, 2.5629154477415054814e+00f,
                                           3.4076084184687189804e+00f, 5.1011486186891552563e+00f, 1.0190008123548032870e+01f
                                           };

        #endregion

        List<float[]> _synBuf = new List<float[]>(2);
        List<int> _bufOffset = new List<int>(2);

        float[] _eq;

        internal LayerDecoderBase()
        {
            StereoMode = StereoMode.Both;
        }

        abstract internal int DecodeFrame(IMpegFrame frame, float[] ch0, float[] ch1);

        internal void SetEQ(float[] eq)
        {
            if (eq == null || eq.Length == 32)
            {
                _eq = eq;
            }
        }

        internal StereoMode StereoMode { get; set; }

        virtual internal void ResetForSeek()
        {
            _synBuf.Clear();
            _bufOffset.Clear();
        }

        float[] ippuv = new float[512];

        protected void InversePolyPhase(int channel, float[] data)
        {
            float[] synBuf;
            int k;
            GetBufAndOffset(channel, out synBuf, out k);

            if (_eq != null)
            {
                for (int i = 0; i < 32; i++)
                {
                    data[i] *= _eq[i];
                }
            }

            DCT32(data, synBuf, k);

            BuildUVec(ippuv, synBuf, k);

            DewindowOutput(ippuv, data);
        }

        void GetBufAndOffset(int channel, out float[] synBuf, out int k)
        {
            while (_synBuf.Count <= channel)
            {
                _synBuf.Add(new float[1024]);
            }

            while (_bufOffset.Count <= channel)
            {
                _bufOffset.Add(0);
            }

            synBuf = _synBuf[channel];
            k = _bufOffset[channel];

            k = (k - 32) & 511;
            _bufOffset[channel] = k;
        }

        float[] ei32 = new float[16], eo32 = new float[16], oi32 = new float[16], oo32 = new float[16];

        void DCT32(float[] _in, float[] _out, int k)
        {
            int i;

            for (i = 0; i < 16; i++)
            {
                ei32[i] = _in[i] + _in[31 - i];
                oi32[i] = (_in[i] - _in[31 - i]) * SYNTH_COS64_TABLE[2 * i];
            }

            DCT16(ei32, eo32);
            DCT16(oi32, oo32);

            for (i = 0; i < 15; i++)
            {
                _out[2 * i + k] = eo32[i];
                _out[2 * i + 1 + k] = oo32[i] + oo32[i + 1];
            }
            _out[30 + k] = eo32[15];
            _out[31 + k] = oo32[15];
        }

        float[] ei16 = new float[8], eo16 = new float[8], oi16 = new float[8], oo16 = new float[8];

        void DCT16(float[] _in, float[] _out)
        {
            float a, b;

            a = _in[0]; b = _in[15];
            ei16[0] = a + b;
            oi16[0] = (a - b) * SYNTH_COS64_TABLE[1];
            a = _in[1]; b = _in[14];
            ei16[1] = a + b;
            oi16[1] = (a - b) * SYNTH_COS64_TABLE[5];
            a = _in[2]; b = _in[13];
            ei16[2] = a + b;
            oi16[2] = (a - b) * SYNTH_COS64_TABLE[9];
            a = _in[3]; b = _in[12];
            ei16[3] = a + b;
            oi16[3] = (a - b) * SYNTH_COS64_TABLE[13];
            a = _in[4]; b = _in[11];
            ei16[4] = a + b;
            oi16[4] = (a - b) * SYNTH_COS64_TABLE[17];
            a = _in[5]; b = _in[10];
            ei16[5] = a + b;
            oi16[5] = (a - b) * SYNTH_COS64_TABLE[21];
            a = _in[6]; b = _in[9];
            ei16[6] = a + b;
            oi16[6] = (a - b) * SYNTH_COS64_TABLE[25];
            a = _in[7]; b = _in[8];
            ei16[7] = a + b;
            oi16[7] = (a - b) * SYNTH_COS64_TABLE[29];

            DCT8(ei16, eo16);
            DCT8(oi16, oo16);

            _out[0] = eo16[0];
            _out[1] = oo16[0] + oo16[1];
            _out[2] = eo16[1];
            _out[3] = oo16[1] + oo16[2];
            _out[4] = eo16[2];
            _out[5] = oo16[2] + oo16[3];
            _out[6] = eo16[3];
            _out[7] = oo16[3] + oo16[4];
            _out[8] = eo16[4];
            _out[9] = oo16[4] + oo16[5];
            _out[10] = eo16[5];
            _out[11] = oo16[5] + oo16[6];
            _out[12] = eo16[6];
            _out[13] = oo16[6] + oo16[7];
            _out[14] = eo16[7];
            _out[15] = oo16[7];
        }

        float[] ei8 = new float[4], tmp8 = new float[6], oi8 = new float[4], oo8 = new float[4];

        void DCT8(float[] _in, float[] _out)
        {
            /* Even indices */
            ei8[0] = _in[0] + _in[7];
            ei8[1] = _in[3] + _in[4];
            ei8[2] = _in[1] + _in[6];
            ei8[3] = _in[2] + _in[5];

            tmp8[0] = ei8[0] + ei8[1];
            tmp8[1] = ei8[2] + ei8[3];
            tmp8[2] = (ei8[0] - ei8[1]) * SYNTH_COS64_TABLE[7];
            tmp8[3] = (ei8[2] - ei8[3]) * SYNTH_COS64_TABLE[23];
            tmp8[4] = (float)((tmp8[2] - tmp8[3]) * INV_SQRT_2);

            _out[0] = tmp8[0] + tmp8[1];
            _out[2] = tmp8[2] + tmp8[3] + tmp8[4];
            _out[4] = (float)((tmp8[0] - tmp8[1]) * INV_SQRT_2);
            _out[6] = tmp8[4];

            /* Odd indices */
            oi8[0] = (_in[0] - _in[7]) * SYNTH_COS64_TABLE[3];
            oi8[1] = (_in[1] - _in[6]) * SYNTH_COS64_TABLE[11];
            oi8[2] = (_in[2] - _in[5]) * SYNTH_COS64_TABLE[19];
            oi8[3] = (_in[3] - _in[4]) * SYNTH_COS64_TABLE[27];

            tmp8[0] = oi8[0] + oi8[3];
            tmp8[1] = oi8[1] + oi8[2];
            tmp8[2] = (oi8[0] - oi8[3]) * SYNTH_COS64_TABLE[7];
            tmp8[3] = (oi8[1] - oi8[2]) * SYNTH_COS64_TABLE[23];
            tmp8[4] = tmp8[2] + tmp8[3];
            tmp8[5] = (float)((tmp8[2] - tmp8[3]) * INV_SQRT_2);

            oo8[0] = tmp8[0] + tmp8[1];
            oo8[1] = tmp8[4] + tmp8[5];
            oo8[2] = (float)((tmp8[0] - tmp8[1]) * INV_SQRT_2);
            oo8[3] = tmp8[5];

            _out[1] = oo8[0] + oo8[1];
            _out[3] = oo8[1] + oo8[2];
            _out[5] = oo8[2] + oo8[3];
            _out[7] = oo8[3];
        }

        void BuildUVec(float[] u_vec, float[] cur_synbuf, int k)
        {
            int i, j, uvp = 0;

            for (j = 0; j < 8; j++)
            {
                for (i = 0; i < 16; i++)
                {
                    /* Copy first 32 elements */
                    u_vec[uvp + i] = cur_synbuf[k + i + 16];
                    u_vec[uvp + i + 17] = -cur_synbuf[k + 31 - i];
                }

                /* k wraps at the synthesis buffer boundary  */
                k = (k + 32) & 511;

                for (i = 0; i < 16; i++)
                {
                    /* Copy next 32 elements */
                    u_vec[uvp + i + 32] = -cur_synbuf[k + 16 - i];
                    u_vec[uvp + i + 48] = -cur_synbuf[k + i];
                }
                u_vec[uvp + 16] = 0;

                /* k wraps at the synthesis buffer boundary  */
                k = (k + 32) & 511;
                uvp += 64;
            }
        }

        void DewindowOutput(float[] u_vec, float[] samples)
        {
            for (int i = 0; i < 512; i++)
            {
                u_vec[i] *= DEWINDOW_TABLE[i];
            }

            for (int i = 0; i < 32; i++)
            {
                float sum = u_vec[i];
                sum += u_vec[i + (1 << 5)];
                sum += u_vec[i + (2 << 5)];
                sum += u_vec[i + (3 << 5)];
                sum += u_vec[i + (4 << 5)];
                sum += u_vec[i + (5 << 5)];
                sum += u_vec[i + (6 << 5)];
                sum += u_vec[i + (7 << 5)];
                sum += u_vec[i + (8 << 5)];
                sum += u_vec[i + (9 << 5)];
                sum += u_vec[i + (10 << 5)];
                sum += u_vec[i + (11 << 5)];
                sum += u_vec[i + (12 << 5)];
                sum += u_vec[i + (13 << 5)];
                sum += u_vec[i + (14 << 5)];
                sum += u_vec[i + (15 << 5)];
                u_vec[i] = sum;
            }

            for (int i = 0; i < 32; i++)
            {
                samples[i] = u_vec[i];
            }
        }
    }
}

// ---- Decoder/LayerIDecoder.cs ----
namespace NLayer.Decoder
{
    // Layer I is really just a special case of Layer II...  1 granule, 4 allocation bits per subband, 1 scalefactor per active subband, no grouping
    // That (of course) means we literally have no logic here
    class LayerIDecoder : LayerIIDecoderBase
    {
        static internal bool GetCRC(MpegFrame frame, ref uint crc)
        {
            return LayerIIDecoderBase.GetCRC(frame, _rateTable, _allocLookupTable, false, ref crc);
        }

        // this is simple: all 32 subbands have a 4-bit allocations, and positive allocation values are {bits per sample} - 1
        static readonly int[] _rateTable = { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };

        static readonly int[][] _allocLookupTable = { new int[] { 4, 0, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 } };

        internal LayerIDecoder() : base(_allocLookupTable, 1) { }

        protected override int[] GetRateTable(IMpegFrame frame)
        {
            return _rateTable;
        }

        protected override void ReadScaleFactorSelection(IMpegFrame frame, int[][] scfsi, int channels)
        {
            // this is a no-op since the base logic uses "2" as the "has energy" marker
        }
    }
}

// ---- Decoder/LayerIIDecoder.cs ----
namespace NLayer.Decoder
{
    // there's not much we have to do here... table selection, granule count, scalefactor selection
    class LayerIIDecoder : LayerIIDecoderBase
    {
        static internal bool GetCRC(MpegFrame frame, ref uint crc)
        {
            return LayerIIDecoderBase.GetCRC(frame, SelectTable(frame), _allocLookupTable, true, ref crc);
        }

        // figure out which rate table to use...  basically, high-rate full, high-rate limited, low-rate limited, low-rate minimal, and LSF.
        static int[] SelectTable(IMpegFrame frame)
        {
            var bitRatePerChannel = (frame.BitRate / (frame.ChannelMode == MpegChannelMode.Mono ? 1 : 2)) / 1000;

            if (frame.Version == MpegVersion.Version1)
            {
                if ((bitRatePerChannel >= 56 && bitRatePerChannel <= 80) || (frame.SampleRate == 48000 && bitRatePerChannel >= 56))
                {
                    return _rateLookupTable[0];   // high-rate, 27 subbands
                }
                else if (frame.SampleRate != 48000 && bitRatePerChannel >= 96)
                {
                    return _rateLookupTable[1];   // high-rate, 30 subbands
                }
                else if (frame.SampleRate != 32000 && bitRatePerChannel <= 48)
                {
                    return _rateLookupTable[2];   // low-rate, 8 subbands
                }
                else
                {
                    return _rateLookupTable[3];   // low-rate, 12 subbands
                }
            }
            else
            {
                return _rateLookupTable[4];   // lsf, 30 subbands
            }
        }

        // this table tells us which allocation lookup list to use for each subband
        // note that each row has the same number of elements as there are subbands for that type...
        static readonly int[][] _rateLookupTable = {
                                                       //          0  1  2  3  4  5  6  7  8  9 10 11 12 13 14 15 16 17 18 19 20 21 22 23 24 25 26 27 28 29
                                                       new int[] { 3, 3, 3, 2, 2, 2, 2, 2, 2, 2, 2, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0 },             // high-rate, 27 subbands
                                                       new int[] { 3, 3, 3, 2, 2, 2, 2, 2, 2, 2, 2, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0 },    // high-rate, 30 subbands
                                                       new int[] { 4, 4, 5, 5, 5, 5, 5, 5 },                                                                      // low-rate, 7 subbands
                                                       new int[] { 4, 4, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5 },                                                          // low-rate, 12 subbands
                                                       new int[] { 6, 6, 6, 6, 5, 5, 5, 5, 5, 5, 5, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7 },    // lsf, 30 subbands
                                                   };

        // this tells the decode logic: a) how many bits per allocation, and b) how many bits per sample for the give allocation value
        //  if negative, read -x bits and handle as a group
        static readonly int[][] _allocLookupTable = {
                                                        //       bits   0   1   2   3   4   5   6   7   8   9  10  11  12  13  14  15
                                                        new int[] { 2,  0, -5, -7, 16 },                                                 // 0 (II)
                                                        new int[] { 3,  0, -5, -7,  3,-10,  4,  5, 16 },                                 // 1 (II)
                                                        new int[] { 4,  0, -5, -7,  3,-10,  4,  5,  6,  7,  8,  9, 10, 11, 12, 13, 16 }, // 2 (II)
                                                        new int[] { 4,  0, -5,  3,  4,  5,  6,  7,  8,  9, 10, 11, 12, 13, 14, 15, 16 }, // 3 (II)
                                                        new int[] { 4,  0, -5, -7,-10,  4,  5,  6,  7,  8,  9, 10, 11, 12, 13, 14, 15 }, // 4 (II, 4, 4 bits per alloc)
                                                        new int[] { 3,  0, -5, -7,-10,  4,  5,  6,  7 },                                 // 5 (II, 4, 3 bits per alloc)
                                                        new int[] { 4,  0, -5, -7,  3,-10,  4,  5,  6,  7,  8,  9, 10, 11, 12, 13, 14 }, // 6 (II)
                                                        new int[] { 2,  0, -5, -7,-10 },                                                 // 7 (II, 4, 2 bits per alloc)
                                                    };

        internal LayerIIDecoder() : base(_allocLookupTable, 3) { }

        protected override int[] GetRateTable(IMpegFrame frame)
        {
            return SelectTable(frame);
        }

        protected override void ReadScaleFactorSelection(IMpegFrame frame, int[][] scfsi, int channels)
        {
            // we'll never have more than 30 active subbands
            for (int sb = 0; sb < 30; sb++)
            {
                for (int ch = 0; ch < channels; ch++)
                {
                    if (scfsi[ch][sb] == 2)
                    {
                        scfsi[ch][sb] = frame.ReadBits(2);
                    }
                }
            }
        }
    }
}

// ---- Decoder/LayerIIDecoderBase.cs ----
namespace NLayer.Decoder
{
    // Layers I & II are basically identical...  Layer II adds sample grouping, per subband allocation schemes, and granules
    // Because of this fact, we can use the same decoder for both
    abstract class LayerIIDecoderBase : LayerDecoderBase
    {
        protected const int SSLIMIT = 12;

        static protected bool GetCRC(MpegFrame frame, int[] rateTable, int[][] allocLookupTable, bool readScfsiBits, ref uint crc)
        {
            // ugh...  we basically have to re-implement the allocation logic here.

            // keep up with how many active subbands we need to read selection info for
            var scfsiBits = 0;

            // only read as many subbands as we actually need; pay attention to the intensity stereo subbands
            var subbandCount = rateTable.Length;
            var jsbound = subbandCount;
            if (frame.ChannelMode == MpegChannelMode.JointStereo)
            {
                jsbound = frame.ChannelModeExtension * 4 + 4;
            }

            // read the full stereo subbands
            var channels = frame.ChannelMode == MpegChannelMode.Mono ? 1 : 2;
            var sb = 0;
            for (; sb < jsbound; sb++)
            {
                var bits = allocLookupTable[rateTable[sb]][0];
                for (int ch = 0; ch < channels; ch++)
                {
                    var alloc = frame.ReadBits(bits);
                    if (alloc > 0) scfsiBits += 2;

                    MpegFrame.UpdateCRC(alloc, bits, ref crc);
                }
            }

            // read the intensity stereo subbands
            for (; sb < subbandCount; sb++)
            {
                var bits = allocLookupTable[rateTable[sb]][0];

                var alloc = frame.ReadBits(bits);
                if (alloc > 0) scfsiBits += channels * 2;

                MpegFrame.UpdateCRC(alloc, bits, ref crc);
            }

            // finally, read the scalefac selection bits
            if (readScfsiBits)
            {
                while (scfsiBits >= 2)
                {
                    MpegFrame.UpdateCRC(frame.ReadBits(2), 2, ref crc);
                    scfsiBits -= 2;
                }
            }

            return true;
        }

        #region Lookup Tables

        // this is from the formula: C = 1 / (1 / (1 << (Bits / 2 + Bits % 2 - 1)) + .5f)
        // index by real bits (Bits / 2 + Bits % 2 - 1)
        static readonly float[] _groupedC = { 0, 0, 1.33333333333f, 1.60000000000f, 1.77777777777f };

        // these are always -0.5
        // index by real bits (Bits / 2 + Bits % 2 - 1)
        static readonly float[] _groupedD = { 0, 0, -0.5f, -0.5f, -0.5f };

        // this is from the formula: 1 / (1 - (1f / (1 << Bits)))
        // index by bits
        static readonly float[] _C = {
                                         0.00000000000f,
                                         0.00000000000f, 1.33333333333f, 1.14285714286f, 1.06666666666f, 1.03225806452f, 1.01587301587f, 1.00787401575f, 1.00392156863f,
                                         1.00195694716f, 1.00097751711f, 1.00048851979f, 1.00024420024f, 1.00012208522f, 1.00006103888f, 1.00003051851f, 1.00001525902f
                                     };

        // this is from the formula: 1f / (1 << Bits - 1) - 1
        // index by bits
        static readonly float[] _D = {
                                         0.00000000000f - 0f,
                                         0.00000000000f - 0f, 0.50000000000f - 1f, 0.25000000000f - 1f, 0.12500000000f - 1f, 0.062500000000f - 1f, 0.03125000000f - 1f, 0.01562500000f - 1f, 0.00781250000f - 1f,
                                         0.00390625000f - 1f, 0.00195312500f - 1f, 0.00097656250f - 1f, 0.00048828125f - 1f, 0.000244140630f - 1f, 0.00012207031f - 1f, 0.00006103516f - 1f, 0.00003051758f - 1f
                                     };

        // this is from a (really annoying) formula:
        //   x = Math.Pow(4, 1 / ((2 << (idx % 3) + 1) - (idx % 3))) / (1 << (idx / 3))
        // Basically...
        //   [0] = Math.Pow(4, 1 / 2), [1] = Math.Pow(4, 1 / 3), [2] = Math.Pow(4, 1 / 6)
        //   For every remaining element, calculate (in order): [idx] = [idx - 3] / 2
        static readonly float[] _denormalMultiplier = {
                                                          2.00000000000000f, 1.58740105196820f, 1.25992104989487f, 1.00000000000000f, 0.79370052598410f, 0.62996052494744f, 0.50000000000000f, 0.39685026299205f,
                                                          0.31498026247372f, 0.25000000000000f, 0.19842513149602f, 0.15749013123686f, 0.12500000000000f, 0.09921256574801f, 0.07874506561843f, 0.06250000000000f,
                                                          0.04960628287401f, 0.03937253280921f, 0.03125000000000f, 0.02480314143700f, 0.01968626640461f, 0.01562500000000f, 0.01240157071850f, 0.00984313320230f,
                                                          0.00781250000000f, 0.00620078535925f, 0.00492156660115f, 0.00390625000000f, 0.00310039267963f, 0.00246078330058f, 0.00195312500000f, 0.00155019633981f,
                                                          0.00123039165029f, 0.00097656250000f, 0.00077509816991f, 0.00061519582514f, 0.00048828125000f, 0.00038754908495f, 0.00030759791257f, 0.00024414062500f,
                                                          0.00019377454248f, 0.00015379895629f, 0.00012207031250f, 0.00009688727124f, 0.00007689947814f, 0.00006103515625f, 0.00004844363562f, 0.00003844973907f,
                                                          0.00003051757813f, 0.00002422181781f, 0.00001922486954f, 0.00001525878906f, 0.00001211090890f, 0.00000961243477f, 0.00000762939453f, 0.00000605545445f,
                                                          0.00000480621738f, 0.00000381469727f, 0.00000302772723f, 0.00000240310869f, 0.00000190734863f, 0.00000151386361f, 0.00000120155435f, 0.00000095367432f
                                                      };

        #endregion

        int _channels, _jsbound, _granuleCount;
        int[][] _allocLookupTable, _scfsi, _samples;
        int[][][] _scalefac;
        float[] _polyPhaseBuf;
        float[][] _chanBufs = new float[2][];

        int[][] _allocation;

        protected LayerIIDecoderBase(int[][] allocLookupTable, int granuleCount)
            : base()
        {
            _allocLookupTable = allocLookupTable;
            _granuleCount = granuleCount;

            _allocation = new int[][] { new int[SBLIMIT], new int[SBLIMIT] };
            _scfsi = new int[][] { new int[SBLIMIT], new int[SBLIMIT] };
            _samples = new int[][] { new int[SBLIMIT * SSLIMIT * _granuleCount], new int[SBLIMIT * SSLIMIT * _granuleCount] };

            // NB: ReadScaleFactors(...) requires all three granules, even in Layer I
            _scalefac = new int[][][] { new int[3][], new int[3][] };
            for (int i = 0; i < 3; i++)
            {
                _scalefac[0][i] = new int[SBLIMIT];
                _scalefac[1][i] = new int[SBLIMIT];
            }

            _polyPhaseBuf = new float[SBLIMIT];
        }

        internal override int DecodeFrame(IMpegFrame frame, float[] ch0, float[] ch1)
        {
            InitFrame(frame);

            var rateTable = GetRateTable(frame);

            ReadAllocation(frame, rateTable);

            for (int i = 0; i < _scfsi[0].Length; i++)
            {
                // Since Layer II has to know which subbands have energy, we use the "Layer I valid" selection to mark that energy is present.
                // That way Layer I doesn't have to do anything else.
                _scfsi[0][i] = _allocation[0][i] != 0 ? 2 : -1;
                _scfsi[1][i] = _allocation[1][i] != 0 ? 2 : -1;
            }
            ReadScaleFactorSelection(frame, _scfsi, _channels);

            ReadScaleFactors(frame);

            ReadSamples(frame);

            return DecodeSamples(ch0, ch1);
        }

        // this just reads the channel mode and set a few flags
        void InitFrame(IMpegFrame frame)
        {
            switch (frame.ChannelMode)
            {
                case MpegChannelMode.Mono:
                    _channels = 1;
                    _jsbound = SBLIMIT;
                    break;
                case MpegChannelMode.JointStereo:
                    _channels = 2;
                    _jsbound = frame.ChannelModeExtension * 4 + 4;
                    break;
                default:
                    _channels = 2;
                    _jsbound = SBLIMIT;
                    break;
            }
        }

        abstract protected int[] GetRateTable(IMpegFrame frame);

        void ReadAllocation(IMpegFrame frame, int[] rateTable)
        {
            var _subBandCount = rateTable.Length;
            if (_jsbound > _subBandCount) _jsbound = _subBandCount;

            Array.Clear(_allocation[0], 0, SBLIMIT);
            Array.Clear(_allocation[1], 0, SBLIMIT);

            int sb = 0;
            for (; sb < _jsbound; sb++)
            {
                var table = _allocLookupTable[rateTable[sb]];
                var bits = table[0];
                for (int ch = 0; ch < _channels; ch++)
                {
                    _allocation[ch][sb] = table[frame.ReadBits(bits) + 1];
                }
            }
            for (; sb < _subBandCount; sb++)
            {
                var table = _allocLookupTable[rateTable[sb]];
                _allocation[0][sb] = _allocation[1][sb] = table[frame.ReadBits(table[0]) + 1];
            }
        }

        abstract protected void ReadScaleFactorSelection(IMpegFrame frame, int[][] scfsi, int channels);

        void ReadScaleFactors(IMpegFrame frame)
        {
            for (int sb = 0; sb < SBLIMIT; sb++)
            {
                for (int ch = 0; ch < _channels; ch++)
                {
                    switch (_scfsi[ch][sb])
                    {
                        case 0:
                            // all three
                            _scalefac[ch][0][sb] = frame.ReadBits(6);
                            _scalefac[ch][1][sb] = frame.ReadBits(6);
                            _scalefac[ch][2][sb] = frame.ReadBits(6);
                            break;
                        case 1:
                            // only two (2 = 1)
                            _scalefac[ch][0][sb] =
                            _scalefac[ch][1][sb] = frame.ReadBits(6);
                            _scalefac[ch][2][sb] = frame.ReadBits(6);
                            break;
                        case 2:
                            // only one (3 = 2 = 1)
                            _scalefac[ch][0][sb] =
                            _scalefac[ch][1][sb] =
                            _scalefac[ch][2][sb] = frame.ReadBits(6);
                            break;
                        case 3:
                            // only two (3 = 2)
                            _scalefac[ch][0][sb] = frame.ReadBits(6);
                            _scalefac[ch][1][sb] =
                            _scalefac[ch][2][sb] = frame.ReadBits(6);
                            break;
                        default:
                            // none
                            _scalefac[ch][0][sb] = 63;
                            _scalefac[ch][1][sb] = 63;
                            _scalefac[ch][2][sb] = 63;
                            break;
                    }
                }
            }
        }

        void ReadSamples(IMpegFrame frame)
        {
            // load in all the data for this frame (1152 samples in this case)
            // NB: we flatten these into output order
            for (int ss = 0, idx = 0; ss < SSLIMIT; ss++, idx += SBLIMIT * (_granuleCount - 1))
            {
                for (int sb = 0; sb < SBLIMIT; sb++, idx++)
                {
                    for (int ch = 0; ch < _channels; ch++)
                    {
                        if (ch == 0 || sb < _jsbound)
                        {
                            var alloc = _allocation[ch][sb];
                            if (alloc != 0)
                            {
                                if (alloc < 0)
                                {
                                    // grouping (Layer II only, so we don't have to play with the granule count)
                                    // NB: 3 samples are packed in one -alloc-bit codeword; the digit base
                                    //     is nlevels (3, 5, or 9), one power of two below the C/D index.
                                    var val = frame.ReadBits(-alloc);
                                    var levels = (1 << (-alloc / 2 + -alloc % 2 - 2)) + 1;

                                    _samples[ch][idx] = val % levels;
                                    val /= levels;
                                    _samples[ch][idx + SBLIMIT] = val % levels;
                                    _samples[ch][idx + SBLIMIT * 2] = val / levels;
                                }
                                else
                                {
                                    // non-grouping
                                    for (int gr = 0; gr < _granuleCount; gr++)
                                    {
                                        _samples[ch][idx + SBLIMIT * gr] = frame.ReadBits(alloc);
                                    }
                                }
                            }
                            else
                            {
                                // no energy...  zero out the samples
                                for (int gr = 0; gr < _granuleCount; gr++)
                                {
                                    _samples[ch][idx + SBLIMIT * gr] = 0;
                                }
                            }
                        }
                        else
                        {
                            // copy chan 0 to chan 1
                            for (int gr = 0; gr < _granuleCount; gr++)
                            {
                                _samples[1][idx + SBLIMIT * gr] = _samples[0][idx + SBLIMIT * gr];
                            }
                        }
                    }
                }
            }
        }

        int DecodeSamples(float[] ch0, float[] ch1)
        {
            // do our stereo mode setup
            var chanBufs = _chanBufs;
            var startChannel = 0;
            var endChannel = _channels - 1;
            if (_channels == 1 || StereoMode == StereoMode.LeftOnly)
            {
                chanBufs[0] = ch0;
                endChannel = 0;
            }
            else if (StereoMode == StereoMode.RightOnly)
            {
                chanBufs[1] = ch0;  // this is correct... if there's only a single channel output, it goes in channel 0's buffer
                startChannel = 1;
            }
            else    // MpegStereoMode.Both or StereoMode.DownmixToMono
            {
                chanBufs[0] = ch0;
                chanBufs[1] = ch1;
            }

            int idx = 0;
            for (int ch = startChannel; ch <= endChannel; ch++)
            {
                idx = 0;
                for (int gr = 0; gr < _granuleCount; gr++)
                {
                    for (int ss = 0; ss < SSLIMIT; ss++)
                    {
                        for (int sb = 0; sb < SBLIMIT; sb++, idx++)
                        {
                            // do the dequant and the denorm; output to _polyPhaseBuf
                            // NB: Layers I & II use the same algorithm here...  Grouping changes the bit counts, but doesn't change the algo
                            //     - Up to 65534 possible values (65535 does not appear to be usable)
                            //     - All values can be handled with 16-bit logic as long as the correct C and D constants are used
                            //     - Make sure to normalize each sample to 16 bits!

                            var alloc = _allocation[ch][sb];
                            if (alloc != 0)
                            {
                                float[] c, d;
                                if (alloc < 0)
                                {
                                    alloc = -alloc / 2 + -alloc % 2 - 1;
                                    c = _groupedC;
                                    d = _groupedD;
                                }
                                else
                                {
                                    c = _C;
                                    d = _D;
                                }

                                // read sample; normalize, scale & center to [-0.999984741f..0.999984741f]; apply scalefactor
                                _polyPhaseBuf[sb] = c[alloc] * ((_samples[ch][idx] << (16 - alloc)) / 32768f + d[alloc]) * _denormalMultiplier[_scalefac[ch][gr][sb]];
                            }
                            else
                            {
                                // no transmitted energy...
                                _polyPhaseBuf[sb] = 0f;
                            }
                        }

                        // do the polyphase output for this channel, section, and granule
                        base.InversePolyPhase(ch, _polyPhaseBuf);
                        Array.Copy(_polyPhaseBuf, 0, chanBufs[ch], idx - SBLIMIT, SBLIMIT);
                    }
                }
            }

            if (_channels == 2 && StereoMode == NLayer.StereoMode.DownmixToMono)
            {
                for (int i = 0; i < idx; i++)
                {
                    ch0[i] = (ch0[i] + ch1[i]) / 2;
                }
            }

            return idx;
        }
    }
}

// ---- Decoder/LayerIIIDecoder.cs ----
namespace NLayer.Decoder
{
    /// <summary>
    /// Class Implementing Layer 3 Decoder.
    /// </summary>
    sealed class LayerIIIDecoder : LayerDecoderBase
    {
        const int SSLIMIT = 18;

        #region Child Classes

        // This class is based on the Fluendo hybrid logic.
        class HybridMDCT
        {
            const float PI = (float)Math.PI;

            static float[][] _swin;

            static HybridMDCT()
            {
                _swin = new float[][] { new float[36], new float[36], new float[36], new float[36] };

                int i;

                /* type 0 */
                for (i = 0; i < 36; i++)
                    _swin[0][i] = (float)Math.Sin(PI / 36 * (i + 0.5));

                /* type 1 */
                for (i = 0; i < 18; i++)
                    _swin[1][i] = (float)Math.Sin(PI / 36 * (i + 0.5));
                for (i = 18; i < 24; i++)
                    _swin[1][i] = 1.0f;
                for (i = 24; i < 30; i++)
                    _swin[1][i] = (float)Math.Sin(PI / 12 * (i + 0.5 - 18));
                for (i = 30; i < 36; i++)
                    _swin[1][i] = 0.0f;

                /* type 3 */
                for (i = 0; i < 6; i++)
                    _swin[3][i] = 0.0f;
                for (i = 6; i < 12; i++)
                    _swin[3][i] = (float)Math.Sin(PI / 12 * (i + 0.5 - 6));
                for (i = 12; i < 18; i++)
                    _swin[3][i] = 1.0f;
                for (i = 18; i < 36; i++)
                    _swin[3][i] = (float)Math.Sin(PI / 36 * (i + 0.5));

                /* type 2 */
                for (i = 0; i < 12; i++)
                    _swin[2][i] = (float)Math.Sin(PI / 12 * (i + 0.5));
                for (i = 12; i < 36; i++)
                    _swin[2][i] = 0.0f;
            }

            #region Tables

            static float[] icos72_table = {
                                          5.004763425816599609063928255636710673570632934570312500000000e-01f,
                                          5.019099187716736798492433990759309381246566772460937500000000e-01f,
                                          5.043144802900764167574720886477734893560409545898437500000000e-01f,
                                          5.077133059428725614381505693017970770597457885742187500000000e-01f,
                                          5.121397571572545714957414020318537950515747070312500000000000e-01f,
                                          5.176380902050414789528076653368771076202392578125000000000000e-01f,
                                          5.242645625704053236049162478593643754720687866210937500000000e-01f,
                                          5.320888862379560269033618169487453997135162353515625000000000e-01f,
                                          5.411961001461970122150546558259520679712295532226562500000000e-01f,
                                          5.516889594812458552652856269560288637876510620117187500000000e-01f,
                                          5.636909734331712051869089918909594416618347167968750000000000e-01f,
                                          5.773502691896257310588680411456152796745300292968750000000000e-01f,
                                          5.928445237170802961657045671017840504646301269531250000000000e-01f,
                                          6.103872943807280293526673631276935338973999023437500000000000e-01f,
                                          6.302362070051321651931175438221544027328491210937500000000000e-01f,
                                          6.527036446661392821155800447741057723760604858398437500000000e-01f,
                                          6.781708524546284921896699415810871869325637817382812500000000e-01f,
                                          7.071067811865474617150084668537601828575134277343750000000000e-01f,
                                          7.400936164611303658134033867099788039922714233398437500000000e-01f,
                                          7.778619134302061643992942663317080587148666381835937500000000e-01f,
                                          8.213398158522907666068135768000502139329910278320312500000000e-01f,
                                          8.717233978105488612087015098950359970331192016601562500000000e-01f,
                                          9.305794983517888807611484480730723589658737182617187500000000e-01f,
                                          9.999999999999997779553950749686919152736663818359375000000000e-01f,
                                          1.082840285100100219395358180918265134096145629882812500000000e+00f,
                                          1.183100791576249255498964885191526263952255249023437500000000e+00f,
                                          1.306562964876376353728915091778617352247238159179687500000000e+00f,
                                          1.461902200081543146126250576344318687915802001953125000000000e+00f,
                                          1.662754761711521034328598034335300326347351074218750000000000e+00f,
                                          1.931851652578135070115195048856548964977264404296875000000000e+00f,
                                          2.310113157672649020213384574162773787975311279296875000000000e+00f,
                                          2.879385241571815523542454684502445161342620849609375000000000e+00f,
                                          3.830648787770197127855453800293616950511932373046875000000000e+00f,
                                          5.736856622834929808618653623852878808975219726562500000000000e+00f,
                                          1.146279281302667207853573927422985434532165527343750000000000e+01f
                                          };

            #endregion

            List<float[]> _prevBlock;
            List<float[]> _nextBlock;

            internal HybridMDCT()
            {
                _prevBlock = new List<float[]>();
                _nextBlock = new List<float[]>();
            }

            internal void Reset()
            {
                _prevBlock.Clear();
                _nextBlock.Clear();
            }

            void GetPrevBlock(int channel, out float[] prevBlock, out float[] nextBlock)
            {
                while (_prevBlock.Count <= channel)
                {
                    _prevBlock.Add(new float[SSLIMIT * SBLIMIT]);
                }
                while (_nextBlock.Count <= channel)
                {
                    _nextBlock.Add(new float[SSLIMIT * SBLIMIT]);
                }
                prevBlock = _prevBlock[channel];
                nextBlock = _nextBlock[channel];

                // now swap them (see Apply(...) below)
                _nextBlock[channel] = prevBlock;
                _prevBlock[channel] = nextBlock;
            }

            internal void Apply(float[] fsIn, int channel, int blockType, bool doMixed)
            {
                // get the previous & next blocks so we can overlap correctly
                //  NB: we swap each pass so we can add the previous block in a single pass
                float[] prevblck, nextblck;
                GetPrevBlock(channel, out prevblck, out nextblck);

                // now we have a few options for processing blocks...
                int start = 0;
                if (doMixed)
                {
                    // a mixed block always has the first two subbands as blocktype 0
                    LongImpl(fsIn, 0, 2, nextblck, 0);
                    start = 2;
                }

                if (blockType == 2)
                {
                    // this is the only place we care about short blocks
                    ShortImpl(fsIn, start, nextblck);
                }
                else
                {
                    LongImpl(fsIn, start, SBLIMIT, nextblck, blockType);
                }

                // overlap
                for (int i = 0; i < SSLIMIT * SBLIMIT; i++)
                {
                    fsIn[i] += prevblck[i];
                }
            }

            float[] _imdctTemp = new float[SSLIMIT];
            float[] _imdctResult = new float[SSLIMIT * 2];

            float[] _longImdct_H = new float[17];
            float[] _longImdct_h = new float[18];
            float[] _longImdct_even = new float[9];
            float[] _longImdct_odd = new float[9];
            float[] _longImdct_evenIdct = new float[9];
            float[] _longImdct_oddIdct = new float[9];

            float[] _imdct9pt_even_idct = new float[5];
            float[] _imdct9pt_odd_idct = new float[4];

            float[] _shortImdct_H = new float[6];
            float[] _shortImdct_h = new float[6];
            float[] _shortImdct_evenIdct = new float[3];
            float[] _shortImdct_oddIdct = new float[3];

            void LongImpl(float[] fsIn, int sbStart, int sbLimit, float[] nextblck, int blockType)
            {
                for (int sb = sbStart, ofs = sbStart * SSLIMIT; sb < sbLimit; sb++)
                {
                    // IMDCT
                    Array.Copy(fsIn, ofs, _imdctTemp, 0, SSLIMIT);
                    LongIMDCT(_imdctTemp, _imdctResult);

                    // window
                    var win = _swin[blockType];
                    int i = 0;
                    for (; i < SSLIMIT; i++)
                    {
                        fsIn[ofs++] = _imdctResult[i] * win[i];
                    }
                    ofs -= 18;
                    for (; i < SSLIMIT * 2; i++)
                    {
                        nextblck[ofs++] = _imdctResult[i] * win[i];
                    }
                }
            }

            void LongIMDCT(float[] invec, float[] outvec)
            {
                int i;
                float[] H = _longImdct_H, h = _longImdct_h, even = _longImdct_even, odd = _longImdct_odd, even_idct = _longImdct_evenIdct, odd_idct = _longImdct_oddIdct;

                for (i = 0; i < 17; i++)
                    H[i] = invec[i] + invec[i + 1];

                even[0] = invec[0];
                odd[0] = H[0];
                var idx = 0;
                for (i = 1; i < 9; i++, idx += 2)
                {
                    even[i] = H[idx + 1];
                    odd[i] = H[idx] + H[idx + 2];
                }

                imdct_9pt(even, even_idct);
                imdct_9pt(odd, odd_idct);

                for (i = 0; i < 9; i++)
                {
                    odd_idct[i] *= ICOS36_A(i);
                    h[i] = (even_idct[i] + odd_idct[i]) * ICOS72_A(i);
                }
                for ( /* i = 9 */ ; i < 18; i++)
                {
                    h[i] = (even_idct[17 - i] - odd_idct[17 - i]) * ICOS72_A(i);
                }

                /* Rearrange the 18 values from the IDCT to the output vector */
                outvec[0] = h[9];
                outvec[1] = h[10];
                outvec[2] = h[11];
                outvec[3] = h[12];
                outvec[4] = h[13];
                outvec[5] = h[14];
                outvec[6] = h[15];
                outvec[7] = h[16];
                outvec[8] = h[17];

                outvec[9] = -h[17];
                outvec[10] = -h[16];
                outvec[11] = -h[15];
                outvec[12] = -h[14];
                outvec[13] = -h[13];
                outvec[14] = -h[12];
                outvec[15] = -h[11];
                outvec[16] = -h[10];
                outvec[17] = -h[9];

                outvec[35] = outvec[18] = -h[8];
                outvec[34] = outvec[19] = -h[7];
                outvec[33] = outvec[20] = -h[6];
                outvec[32] = outvec[21] = -h[5];
                outvec[31] = outvec[22] = -h[4];
                outvec[30] = outvec[23] = -h[3];
                outvec[29] = outvec[24] = -h[2];
                outvec[28] = outvec[25] = -h[1];
                outvec[27] = outvec[26] = -h[0];
            }

            static float ICOS72_A(int i)
            {
                return icos72_table[2 * i];
            }

            static float ICOS36_A(int i)
            {
                return icos72_table[4 * i + 1];
            }

            void imdct_9pt(float[] invec, float[] outvec)
            {
                int i;
                float[] even_idct = _imdct9pt_even_idct, odd_idct = _imdct9pt_odd_idct;
                float t0, t1, t2;

                /* BEGIN 5 Point IMDCT */
                t0 = invec[6] / 2.0f + invec[0];
                t1 = invec[0] - invec[6];
                t2 = invec[2] - invec[4] - invec[8];

                even_idct[0] = t0 + invec[2] * 0.939692621f
                    + invec[4] * 0.766044443f + invec[8] * 0.173648178f;

                even_idct[1] = t2 / 2.0f + t1;
                even_idct[2] = t0 - invec[2] * 0.173648178f
                    - invec[4] * 0.939692621f + invec[8] * 0.766044443f;

                even_idct[3] = t0 - invec[2] * 0.766044443f
                    + invec[4] * 0.173648178f - invec[8] * 0.939692621f;

                even_idct[4] = t1 - t2;
                /* END 5 Point IMDCT */

                /* BEGIN 4 Point IMDCT */
                {
                    float odd1, odd2;
                    odd1 = invec[1] + invec[3];
                    odd2 = invec[3] + invec[5];
                    t0 = (invec[5] + invec[7]) * 0.5f + invec[1];

                    odd_idct[0] = t0 + odd1 * 0.939692621f + odd2 * 0.766044443f;
                    odd_idct[1] = (invec[1] - invec[5]) * 1.5f - invec[7];
                    odd_idct[2] = t0 - odd1 * 0.173648178f - odd2 * 0.939692621f;
                    odd_idct[3] = t0 - odd1 * 0.766044443f + odd2 * 0.173648178f;
                }
                /* END 4 Point IMDCT */

                /* Adjust for non power of 2 IDCT */
                odd_idct[0] += invec[7] * 0.173648178f;
                odd_idct[1] -= invec[7] * 0.5f;
                odd_idct[2] += invec[7] * 0.766044443f;
                odd_idct[3] -= invec[7] * 0.939692621f;

                /* Post-Twiddle */
                odd_idct[0] *= 0.5f / 0.984807753f;
                odd_idct[1] *= 0.5f / 0.866025404f;
                odd_idct[2] *= 0.5f / 0.64278761f;
                odd_idct[3] *= 0.5f / 0.342020143f;

                for (i = 0; i < 4; i++)
                {
                    outvec[i] = even_idct[i] + odd_idct[i];
                }
                outvec[4] = even_idct[4];
                /* Mirror into the other half of the vector */
                for (i = 5; i < 9; i++)
                {
                    outvec[i] = even_idct[8 - i] - odd_idct[8 - i];
                }
            }

            void ShortImpl(float[] fsIn, int sbStart, float[] nextblck)
            {
                var win = _swin[2];

                for (int sb = sbStart, ofs = sbStart * SSLIMIT; sb < SBLIMIT; sb++, ofs += SSLIMIT)
                {
                    // rearrange vectors
                    for (int i = 0, tmpptr = 0; i < 3; i++)
                    {
                        var v = ofs + i;
                        for (int j = 0; j < 6; j++)
                        {
                            _imdctTemp[tmpptr + j] = fsIn[v];
                            v += 3;
                        }
                        tmpptr += 6;
                    }

                    // short blocks are fun...  3 separate IMDCT's with overlap in two different buffers

                    Array.Clear(fsIn, ofs, 6);

                    // do the first 6 samples
                    ShortIMDCT(_imdctTemp, 0, _imdctResult);
                    Array.Copy(_imdctResult, 0, fsIn, ofs + 6, 12);

                    // now the next 6
                    ShortIMDCT(_imdctTemp, 6, _imdctResult);
                    for (int i = 0; i < 6; i++)
                    {
                        // add the first half to tsOut
                        fsIn[ofs + i + 12] += _imdctResult[i];
                    }
                    Array.Copy(_imdctResult, 6, nextblck, ofs, 6);

                    // now the final 6
                    ShortIMDCT(_imdctTemp, 12, _imdctResult);
                    for (int i = 0; i < 6; i++)
                    {
                        // add the first half to nextblck
                        nextblck[ofs + i] += _imdctResult[i];
                    }
                    Array.Copy(_imdctResult, 6, nextblck, ofs + 6, 6);
                    Array.Clear(nextblck, ofs + 12, 6);
                }
            }

            const float sqrt32 = 0.8660254037844385965883020617184229195117950439453125f;

            void ShortIMDCT(float[] invec, int inIdx, float[] outvec)
            {
                int i;
                float[] H = _shortImdct_H, h = _shortImdct_h, even_idct = _shortImdct_evenIdct, odd_idct = _shortImdct_oddIdct;
                float t0, t1, t2;

                /* Preprocess the input to the two 3-point IDCT's */
                var idx = inIdx;
                for (i = 1; i < 6; i++)
                {
                    H[i] = invec[idx];
                    H[i] += invec[++idx];
                }

                /* 3-point IMDCT */
                t0 = H[4] / 2.0f + invec[inIdx];
                t1 = H[2] * sqrt32;
                even_idct[0] = t0 + t1;
                even_idct[1] = invec[inIdx] - H[4];
                even_idct[2] = t0 - t1;
                /* END 3-point IMDCT */

                /* 3-point IMDCT */
                t2 = H[3] + H[5];

                t0 = (t2) / 2.0f + H[1];
                t1 = (H[1] + H[3]) * sqrt32;
                odd_idct[0] = t0 + t1;
                odd_idct[1] = H[1] - t2;
                odd_idct[2] = t0 - t1;
                /* END 3-point IMDCT */

                /* Post-Twiddle */
                odd_idct[0] *= 0.51763809f;
                odd_idct[1] *= 0.707106781f;
                odd_idct[2] *= 1.931851653f;

                h[0] = (even_idct[0] + odd_idct[0]) * 0.50431448f;
                h[1] = (even_idct[1] + odd_idct[1]) * 0.5411961f;
                h[2] = (even_idct[2] + odd_idct[2]) * 0.630236207f;

                h[3] = (even_idct[2] - odd_idct[2]) * 0.821339816f;
                h[4] = (even_idct[1] - odd_idct[1]) * 1.306562965f;
                h[5] = (even_idct[0] - odd_idct[0]) * 3.830648788f;

                /* Rearrange the 6 values from the IDCT to the output vector */
                outvec[0] = h[3] * _swin[2][0];
                outvec[1] = h[4] * _swin[2][1];
                outvec[2] = h[5] * _swin[2][2];
                outvec[3] = -h[5] * _swin[2][3];
                outvec[4] = -h[4] * _swin[2][4];
                outvec[5] = -h[3] * _swin[2][5];
                outvec[6] = -h[2] * _swin[2][6];
                outvec[7] = -h[1] * _swin[2][7];
                outvec[8] = -h[0] * _swin[2][8];
                outvec[9] = -h[0] * _swin[2][9];
                outvec[10] = -h[1] * _swin[2][10];
                outvec[11] = -h[2] * _swin[2][11];
            }
        }

        #endregion

        static internal bool GetCRC(MpegFrame frame, ref uint crc)
        {
            var cnt = frame.GetSideDataSize();
            while (--cnt >= 0)
            {
                MpegFrame.UpdateCRC(frame.ReadBits(8), 8, ref crc);
            }
            return true;
        }

        HybridMDCT _hybrid = new HybridMDCT();
        BitReservoir _bitRes = new BitReservoir();
        float[][] _decodeFrameChanBufs = new float[2][];

        internal LayerIIIDecoder()
        {
            _tableSelect = new int[][][]
            {
                new int[][] { new int[3], new int[3] },
                new int[][] { new int[3], new int[3] },
            };

            _subblockGain = new float[][][]
            {
                new float[][] { new float[3], new float[3] },
                new float[][] { new float[3], new float[3] },
            };
        }

        internal override int DecodeFrame(IMpegFrame frame, float[] ch0, float[] ch1)
        {
            // load the frame information
            ReadSideInfo(frame);

            // load the frame's main data
            if (!_bitRes.AddBits(frame, _mainDataBegin))
            {
                return 0;
            }

            // prep the reusable tables
            PrepTables(frame);

            // do our stereo mode setup
            var chanBufs = _decodeFrameChanBufs;
            var startChannel = 0;
            var endChannel = _channels - 1;
            if (_channels == 1 || StereoMode == StereoMode.LeftOnly || StereoMode == StereoMode.DownmixToMono)
            {
                chanBufs[0] = ch0;
                endChannel = 0;
            }
            else if (StereoMode == StereoMode.RightOnly)
            {
                chanBufs[1] = ch0;  // this is correct... if there's only a single channel output, it goes in channel 0's buffer
                startChannel = 1;
            }
            else    // MpegStereoMode.Both
            {
                chanBufs[0] = ch0;
                chanBufs[1] = ch1;
            }

            // get the granule count
            int granules;
            if (frame.Version == MpegVersion.Version1)
            {
                granules = 2;
            }
            else
            {
                granules = 1;
            }

            // decode the audio data
            int offset = 0;
            for (var gr = 0; gr < granules; gr++)
            {
                for (var ch = 0; ch < _channels; ch++)
                {
                    // read scale factors
                    int sfbits;
                    if (frame.Version == MpegVersion.Version1)
                    {
                        sfbits = ReadScalefactors(gr, ch);
                    }
                    else
                    {
                        sfbits = ReadLsfScalefactors(gr, ch, frame.ChannelModeExtension);
                    }

                    // huffman & dequant
                    ReadSamples(sfbits, gr, ch);
                }

                // stereo processing
                Stereo(frame.ChannelMode, frame.ChannelModeExtension, gr, frame.Version != MpegVersion.Version1);

                for (int ch = startChannel; ch <= endChannel; ch++)
                {
                    // pull some values so we don't have to index them again later
                    var buf = _samples[ch];
                    var blockType = _blockType[gr][ch];
                    var blockSplit = _blockSplitFlag[gr][ch];
                    var mixedBlock = _mixedBlockFlag[gr][ch];

                    // do the short/long/mixed logic here so it's only done once per channel per granule
                    if (blockSplit && blockType == 2)
                    {
                        if (mixedBlock)
                        {
                            // reorder & antialias mixed blocks
                            Reorder(buf, true);
                            AntiAlias(buf, true);
                        }
                        else
                        {
                            // reorder short blocks
                            Reorder(buf, false);
                        }
                    }
                    else
                    {
                        // antialias long blocks
                        AntiAlias(buf, false);
                    }

                    // hybrid processing
                    _hybrid.Apply(buf, ch, blockType, blockSplit && mixedBlock);

                    // frequency inversion
                    FrequencyInversion(buf);

                    // inverse polyphase
                    InversePolyphase(buf, ch, offset, chanBufs[ch]);
                }

                offset += SBLIMIT * SSLIMIT;
            }

            return offset;
        }

        internal override void ResetForSeek()
        {
            base.ResetForSeek();

            _hybrid.Reset();

            _bitRes.Reset();
        }

        #region Side Info

        #region Variables

        int _channels, _privBits, _mainDataBegin;

        int[][] _scfsi = { new int[4], new int[4] };                //     ch, scfsi_band
        int[][] _part23Length = { new int[2], new int[2] };         // gr, ch
        int[][] _bigValues = { new int[2], new int[2] };            // gr, ch
        float[][] _globalGain = { new float[2], new float[2] };     // gr, ch
        int[][] _scalefacCompress = { new int[2], new int[2] };     // gr, ch
        bool[][] _blockSplitFlag = { new bool[2], new bool[2] };    // gr, ch
        bool[][] _mixedBlockFlag = { new bool[2], new bool[2] };    // gr, ch
        int[][] _blockType = { new int[2], new int[2] };            // gr, ch
        int[][][] _tableSelect;                                     // gr, ch, region
        float[][][] _subblockGain;                                  // gr, ch, window
        int[][] _regionAddress1 = { new int[2], new int[2] };       // gr, ch
        int[][] _regionAddress2 = { new int[2], new int[2] };       // gr, ch
        int[][] _preflag = { new int[2], new int[2] };              // gr, ch
        float[][] _scalefacScale = { new float[2], new float[2] };  // gr, ch
        int[][] _count1TableSelect = { new int[2], new int[2] };    // gr, ch

        static float[] GAIN_TAB =
        {
            1.57009245868378E-16f, 1.86716512307887E-16f, 2.22044604925031E-16f, 2.64057024024816E-16f, 3.14018491736756E-16f, 3.73433024615774E-16f, 4.44089209850063E-16f, 5.28114048049630E-16f,
            6.28036983473509E-16f, 7.46866049231544E-16f, 8.88178419700125E-16f, 1.05622809609926E-15f, 1.25607396694702E-15f, 1.49373209846309E-15f, 1.77635683940025E-15f, 2.11245619219853E-15f,
            2.51214793389404E-15f, 2.98746419692619E-15f, 3.55271367880050E-15f, 4.22491238439706E-15f, 5.02429586778810E-15f, 5.97492839385238E-15f, 7.10542735760100E-15f, 8.44982476879408E-15f,
            1.00485917355761E-14f, 1.19498567877047E-14f, 1.42108547152020E-14f, 1.68996495375882E-14f, 2.00971834711523E-14f, 2.38997135754094E-14f, 2.84217094304040E-14f, 3.37992990751764E-14f,
            4.01943669423047E-14f, 4.77994271508190E-14f, 5.68434188608080E-14f, 6.75985981503528E-14f, 8.03887338846093E-14f, 9.55988543016378E-14f, 1.13686837721616E-13f, 1.35197196300706E-13f,
            1.60777467769219E-13f, 1.91197708603275E-13f, 2.27373675443232E-13f, 2.70394392601411E-13f, 3.21554935538437E-13f, 3.82395417206551E-13f, 4.54747350886464E-13f, 5.40788785202823E-13f,
            6.43109871076876E-13f, 7.64790834413101E-13f, 9.09494701772928E-13f, 1.08157757040564E-12f, 1.28621974215375E-12f, 1.52958166882621E-12f, 1.81898940354586E-12f, 2.16315514081129E-12f,
            2.57243948430750E-12f, 3.05916333765241E-12f, 3.63797880709171E-12f, 4.32631028162258E-12f, 5.14487896861500E-12f, 6.11832667530482E-12f, 7.27595761418343E-12f, 8.65262056324518E-12f,
            1.02897579372300E-11f, 1.22366533506096E-11f, 1.45519152283669E-11f, 1.73052411264903E-11f, 2.05795158744600E-11f, 2.44733067012193E-11f, 2.91038304567337E-11f, 3.46104822529806E-11f,
            4.11590317489199E-11f, 4.89466134024385E-11f, 5.82076609134674E-11f, 6.92209645059613E-11f, 8.23180634978400E-11f, 9.78932268048772E-11f, 1.16415321826935E-10f, 1.38441929011922E-10f,
            1.64636126995680E-10f, 1.95786453609754E-10f, 2.32830643653870E-10f, 2.76883858023845E-10f, 3.29272253991360E-10f, 3.91572907219509E-10f, 4.65661287307739E-10f, 5.53767716047690E-10f,
            6.58544507982719E-10f, 7.83145814439016E-10f, 9.31322574615479E-10f, 1.10753543209538E-09f, 1.31708901596544E-09f, 1.56629162887804E-09f, 1.86264514923096E-09f, 2.21507086419076E-09f,
            2.63417803193088E-09f, 3.13258325775607E-09f, 3.72529029846191E-09f, 4.43014172838152E-09f, 5.26835606386176E-09f, 6.26516651551212E-09f, 7.45058059692383E-09f, 8.86028345676304E-09f,
            1.05367121277235E-08f, 1.25303330310243E-08f, 1.49011611938477E-08f, 1.77205669135261E-08f, 2.10734242554471E-08f, 2.50606660620485E-08f, 2.98023223876953E-08f, 3.54411338270521E-08f,
            4.21468485108941E-08f, 5.01213321240971E-08f, 5.96046447753906E-08f, 7.08822676541044E-08f, 8.42936970217880E-08f, 1.00242664248194E-07f, 1.19209289550781E-07f, 1.41764535308209E-07f,
            1.68587394043576E-07f, 2.00485328496388E-07f, 2.38418579101562E-07f, 2.83529070616417E-07f, 3.37174788087152E-07f, 4.00970656992777E-07f, 4.76837158203125E-07f, 5.67058141232835E-07f,
            6.74349576174305E-07f, 8.01941313985553E-07f, 9.53674316406250E-07f, 1.13411628246567E-06f, 1.34869915234861E-06f, 1.60388262797110E-06f, 1.90734863281250E-06f, 2.26823256493134E-06f,
            2.69739830469722E-06f, 3.20776525594221E-06f, 3.81469726562500E-06f, 4.53646512986268E-06f, 5.39479660939444E-06f, 6.41553051188442E-06f, 7.62939453125000E-06f, 9.07293025972536E-06f,
            1.07895932187889E-05f, 1.28310610237688E-05f, 1.52587890625000E-05f, 1.81458605194507E-05f, 2.15791864375777E-05f, 2.56621220475377E-05f, 3.05175781250000E-05f, 3.62917210389014E-05f,
            4.31583728751555E-05f, 5.13242440950754E-05f, 6.10351562500000E-05f, 7.25834420778029E-05f, 8.63167457503110E-05f, 1.02648488190151E-04f, 1.22070312500000E-04f, 1.45166884155606E-04f,
            1.72633491500622E-04f, 2.05296976380301E-04f, 2.44140625000000E-04f, 2.90333768311211E-04f, 3.45266983001244E-04f, 4.10593952760603E-04f, 4.88281250000000E-04f, 5.80667536622423E-04f,
            6.90533966002488E-04f, 8.21187905521206E-04f, 9.76562500000000E-04f, 1.16133507324485E-03f, 1.38106793200498E-03f, 1.64237581104241E-03f, 1.95312500000000E-03f, 2.32267014648969E-03f,
            2.76213586400995E-03f, 3.28475162208482E-03f, 3.90625000000000E-03f, 4.64534029297938E-03f, 5.52427172801990E-03f, 6.56950324416964E-03f, 7.81250000000000E-03f, 9.29068058595876E-03f,
            1.10485434560398E-02f, 1.31390064883393E-02f, 1.56250000000000E-02f, 1.85813611719175E-02f, 2.20970869120796E-02f, 2.62780129766786E-02f, 3.12500000000000E-02f, 3.71627223438350E-02f,
            4.41941738241592E-02f, 5.25560259533572E-02f, 6.25000000000000E-02f, 7.43254446876701E-02f, 8.83883476483184E-02f, 1.05112051906714E-01f, 1.25000000000000E-01f, 1.48650889375340E-01f,
            1.76776695296637E-01f, 2.10224103813429E-01f, 2.50000000000000E-01f, 2.97301778750680E-01f, 3.53553390593274E-01f, 4.20448207626857E-01f, 5.00000000000000E-01f, 5.94603557501361E-01f,
            7.07106781186547E-01f, 8.40896415253715E-01f, 1.00000000000000E+00f, 1.18920711500272E+00f, 1.41421356237310E+00f, 1.68179283050743E+00f, 2.00000000000000E+00f, 2.37841423000544E+00f,
            2.82842712474619E+00f, 3.36358566101486E+00f, 4.00000000000000E+00f, 4.75682846001088E+00f, 5.65685424949238E+00f, 6.72717132202972E+00f, 8.00000000000000E+00f, 9.51365692002177E+00f,
            1.13137084989848E+01f, 1.34543426440594E+01f, 1.60000000000000E+01f, 1.90273138400435E+01f, 2.26274169979695E+01f, 2.69086852881189E+01f, 3.20000000000000E+01f, 3.80546276800871E+01f,
            4.52548339959390E+01f, 5.38173705762377E+01f, 6.40000000000000E+01f, 7.61092553601742E+01f, 9.05096679918781E+01f, 1.07634741152475E+02f, 1.28000000000000E+02f, 1.52218510720348E+02f,
            1.81019335983756E+02f, 2.15269482304951E+02f, 2.56000000000000E+02f, 3.04437021440696E+02f, 3.62038671967512E+02f, 4.30538964609902E+02f, 5.12000000000000E+02f, 6.08874042881393E+02f,
            7.24077343935025E+02f, 8.61077929219803E+02f, 1.02400000000000E+03f, 1.21774808576279E+03f, 1.44815468787005E+03f, 1.72215585843961E+03f, 2.04800000000000E+03f, 2.43549617152557E+03f,
        };

        #endregion

        void ReadSideInfo(IMpegFrame frame)
        {
            if (frame.Version == MpegVersion.Version1)
            {
                // main_data_begin      9
                _mainDataBegin = frame.ReadBits(9);

                // private_bits         3 or 5
                if (frame.ChannelMode == MpegChannelMode.Mono)
                {
                    _privBits = frame.ReadBits(5);
                    _channels = 1;
                }
                else
                {
                    _privBits = frame.ReadBits(3);
                    _channels = 2;
                }

                for (var ch = 0; ch < _channels; ch++)
                {
                    // scfsi[ch][0...3]     1 x4
                    _scfsi[ch][0] = frame.ReadBits(1);
                    _scfsi[ch][1] = frame.ReadBits(1);
                    _scfsi[ch][2] = frame.ReadBits(1);
                    _scfsi[ch][3] = frame.ReadBits(1);
                }

                for (var gr = 0; gr < 2; gr++)
                {
                    for (var ch = 0; ch < _channels; ch++)
                    {
                        // part2_3_length[gr][ch]        12
                        _part23Length[gr][ch] = frame.ReadBits(12);
                        // big_values[gr][ch]            9
                        _bigValues[gr][ch] = frame.ReadBits(9);
                        // global_gain[gr][ch]           8
                        _globalGain[gr][ch] = GAIN_TAB[frame.ReadBits(8)];
                        // scalefac_compress[gr][ch]     4
                        _scalefacCompress[gr][ch] = frame.ReadBits(4);
                        // blocksplit_flag[gr][ch]       1
                        _blockSplitFlag[gr][ch] = frame.ReadBits(1) == 1;
                        if (_blockSplitFlag[gr][ch])
                        {
                            //   block_type[gr][ch]              2
                            _blockType[gr][ch] = frame.ReadBits(2);
                            //   switch_point[gr][ch]            1
                            _mixedBlockFlag[gr][ch] = frame.ReadBits(1) == 1;
                            //   table_select[gr][ch][0..1]      5 x2
                            _tableSelect[gr][ch][0] = frame.ReadBits(5);
                            _tableSelect[gr][ch][1] = frame.ReadBits(5);
                            _tableSelect[gr][ch][2] = 0;
                            // set the region information
                            if (_blockType[gr][ch] == 2 && !_mixedBlockFlag[gr][ch])
                            {
                                _regionAddress1[gr][ch] = 8;
                            }
                            else
                            {
                                _regionAddress1[gr][ch] = 7;
                            }
                            _regionAddress2[gr][ch] = 20 - _regionAddress1[gr][ch];
                            //   subblock_gain[gr][ch][0..2]     3 x3
                            _subblockGain[gr][ch][0] = frame.ReadBits(3) * -2f;
                            _subblockGain[gr][ch][1] = frame.ReadBits(3) * -2f;
                            _subblockGain[gr][ch][2] = frame.ReadBits(3) * -2f;
                        }
                        else
                        {
                            //   table_select[0..2][gr][ch]      5 x3
                            _tableSelect[gr][ch][0] = frame.ReadBits(5);
                            _tableSelect[gr][ch][1] = frame.ReadBits(5);
                            _tableSelect[gr][ch][2] = frame.ReadBits(5);
                            //   region_address1[gr][ch]         4
                            _regionAddress1[gr][ch] = frame.ReadBits(4);
                            //   region_address2[gr][ch]         3
                            _regionAddress2[gr][ch] = frame.ReadBits(3);
                            // set the block type so it doesn't accidentally carry
                            _blockType[gr][ch] = 0;

                            // make subblock gain equal unity
                            _subblockGain[gr][ch][0] = 0;
                            _subblockGain[gr][ch][1] = 0;
                            _subblockGain[gr][ch][2] = 0;
                        }
                        // preflag[gr][ch]               1
                        _preflag[gr][ch] = frame.ReadBits(1);
                        // scalefac_scale[gr][ch]        1
                        _scalefacScale[gr][ch] = .5f * (1f + frame.ReadBits(1));
                        // count1table_select[gr][ch]    1
                        _count1TableSelect[gr][ch] = frame.ReadBits(1);
                    }
                }
            }
            else    // MPEG 2+
            {
                // main_data_begin      8
                _mainDataBegin = frame.ReadBits(8);

                // private_bits         1 or 2
                if (frame.ChannelMode == MpegChannelMode.Mono)
                {
                    _privBits = frame.ReadBits(1);
                    _channels = 1;
                }
                else
                {
                    _privBits = frame.ReadBits(2);
                    _channels = 2;
                }

                var gr = 0;
                for (var ch = 0; ch < _channels; ch++)
                {
                    // part2_3_length[gr][ch]        12
                    _part23Length[gr][ch] = frame.ReadBits(12);
                    // big_values[gr][ch]            9
                    _bigValues[gr][ch] = frame.ReadBits(9);
                    // global_gain[gr][ch]           8
                    _globalGain[gr][ch] = GAIN_TAB[frame.ReadBits(8)];
                    // scalefac_compress[gr][ch]     9
                    _scalefacCompress[gr][ch] = frame.ReadBits(9);
                    // blocksplit_flag[gr][ch]       1
                    _blockSplitFlag[gr][ch] = frame.ReadBits(1) == 1;
                    if (_blockSplitFlag[gr][ch])
                    {
                        //   block_type[gr][ch]              2
                        _blockType[gr][ch] = frame.ReadBits(2);
                        //   switch_point[gr][ch]            1
                        _mixedBlockFlag[gr][ch] = frame.ReadBits(1) == 1;
                        //   table_select[gr][ch][0..1]      5 x2
                        _tableSelect[gr][ch][0] = frame.ReadBits(5);
                        _tableSelect[gr][ch][1] = frame.ReadBits(5);
                        _tableSelect[gr][ch][2] = 0;
                        // set the region information
                        if (_blockType[gr][ch] == 2 && !_mixedBlockFlag[gr][ch])
                        {
                            _regionAddress1[gr][ch] = 8;
                        }
                        else
                        {
                            _regionAddress1[gr][ch] = 7;
                        }
                        _regionAddress2[gr][ch] = 20 - _regionAddress1[gr][ch];
                        //   subblock_gain[gr][ch][0..2]     3 x3
                        _subblockGain[gr][ch][0] = frame.ReadBits(3) * -2f;
                        _subblockGain[gr][ch][1] = frame.ReadBits(3) * -2f;
                        _subblockGain[gr][ch][2] = frame.ReadBits(3) * -2f;
                    }
                    else
                    {
                        //   table_select[0..2][gr][ch]      5 x3
                        _tableSelect[gr][ch][0] = frame.ReadBits(5);
                        _tableSelect[gr][ch][1] = frame.ReadBits(5);
                        _tableSelect[gr][ch][2] = frame.ReadBits(5);
                        //   region_address1[gr][ch]         4
                        _regionAddress1[gr][ch] = frame.ReadBits(4);
                        //   region_address2[gr][ch]         3
                        _regionAddress2[gr][ch] = frame.ReadBits(3);
                        // set the block type so it doesn't accidentally carry
                        _blockType[gr][ch] = 0;

                        // make subblock gain equal unity
                        _subblockGain[gr][ch][0] = 0;
                        _subblockGain[gr][ch][1] = 0;
                        _subblockGain[gr][ch][2] = 0;
                    }
                    // scalefac_scale[gr][ch]        1
                    _scalefacScale[gr][ch] = .5f * (1f + frame.ReadBits(1));
                    // count1table_select[gr][ch]    1
                    _count1TableSelect[gr][ch] = frame.ReadBits(1);
                }
            }
        }

        #endregion

        #region Precalc Table Prep

        #region Variables

        int[] _sfBandIndexL, _sfBandIndexS;

        // these are byte[] to save memory
        byte[] _cbLookupL = new byte[SSLIMIT * SBLIMIT], _cbLookupS = new byte[SSLIMIT * SBLIMIT], _cbwLookupS = new byte[SSLIMIT * SBLIMIT];
        int _cbLookupSR;

        static readonly int[][] _sfBandIndexLTable = {
                                                         // MPEG 1
                                                         // 44.1 kHz
                                                         new int[] { 0, 4, 8, 12, 16, 20, 24, 30, 36, 44, 52, 62, 74, 90, 110, 134, 162, 196, 238, 288, 342, 418, 576 },
                                                         // 48 kHz
                                                         new int[] { 0, 4, 8, 12, 16, 20, 24, 30, 36, 42, 50, 60, 72, 88, 106, 128, 156, 190, 230, 276, 330, 384, 576 },
                                                         // 32 kHz
                                                         new int[] { 0, 4, 8, 12, 16, 20, 24, 30, 36, 44, 54, 66, 82, 102, 126, 156, 194, 240, 296, 364, 448, 550, 576 },

                                                         // MPEG 2
                                                         // 22.05 kHz
                                                         new int[] { 0, 6, 12, 18, 24, 30, 36, 44, 54, 66, 80, 96, 116, 140, 168, 200, 238, 284, 336, 396, 464, 522, 576 },
                                                         // 24 kHz
                                                         new int[] { 0, 6, 12, 18, 24, 30, 36, 44, 54, 66, 80, 96, 114, 136, 162, 194, 232, 278, 330, 394, 464, 540, 576 },
                                                         // 16 kHz
                                                         new int[] { 0, 6, 12, 18, 24, 30, 36, 44, 54, 66, 80, 96, 116, 140, 168, 200, 238, 284, 336, 396, 464, 522, 576 },

                                                         // MPEG 2.5
                                                         // 11.025 kHz
                                                         new int[] { 0, 6, 12, 18, 24, 30, 36, 44, 54, 66, 80, 96, 116, 140, 168, 200, 238, 284, 336, 396, 464, 522, 576 },
                                                         // 12 kHz
                                                         new int[] { 0, 6, 12, 18, 24, 30, 36, 44, 54, 66, 80, 96, 116, 140, 168, 200, 238, 284, 336, 396, 464, 522, 576 },
                                                         // 8 kHz
                                                         new int[] { 0, 12, 24, 36, 48, 60, 72, 88, 108, 132, 160, 192, 232, 280, 336, 400, 476, 566, 568, 570, 572, 574, 576 },
                                                     };

        static readonly int[][] _sfBandIndexSTable = {
                                                         // MPEG 1
                                                         // 44.1 kHz
                                                         new int[] { 0, 4, 8, 12, 16, 22, 30, 40, 52, 66, 84, 106, 136, 192 },
                                                         // 48 kHz
                                                         new int[] { 0, 4, 8, 12, 16, 22, 28, 38, 50, 64, 80, 100, 126, 192 },
                                                         // 32 kHz
                                                         new int[] { 0, 4, 8, 12, 16, 22, 30, 42, 58, 78, 104, 138, 180, 192 },

                                                         // MPEG 2
                                                         // 22.05 kHz
                                                         new int[] { 0, 4, 8, 12, 18, 24, 32, 42, 56, 74, 100, 132, 174, 192 },
                                                         // 24 kHz
                                                         new int[] { 0, 4, 8, 12, 18, 26, 36, 48, 62, 80, 104, 136, 180, 192 },
                                                         // 16 kHz
                                                         new int[] { 0, 4, 8, 12, 18, 26, 36, 48, 62, 80, 104, 134, 174, 192 },

                                                         // MPEG 2.5
                                                         // 11.025 kHz
                                                         new int[] { 0, 4, 8, 12, 18, 26, 36, 48, 62, 80, 104, 134, 174, 192 },
                                                         // 12 kHz
                                                         new int[] { 0, 4, 8, 12, 18, 26, 36, 48, 62, 80, 104, 134, 174, 192 },
                                                         // 8 kHz
                                                         new int[] { 0, 8, 16, 24, 36, 52, 72, 96, 124, 160, 162, 164, 166, 192 },
                                                     };

        #endregion

        void PrepTables(IMpegFrame frame)
        {
            if (_cbLookupSR != frame.SampleRate)
            {
                switch (frame.SampleRate)
                {
                    case 44100:
                        _sfBandIndexL = _sfBandIndexLTable[0];
                        _sfBandIndexS = _sfBandIndexSTable[0];
                        break;
                    case 48000:
                        _sfBandIndexL = _sfBandIndexLTable[1];
                        _sfBandIndexS = _sfBandIndexSTable[1];
                        break;
                    case 32000:
                        _sfBandIndexL = _sfBandIndexLTable[2];
                        _sfBandIndexS = _sfBandIndexSTable[2];
                        break;

                    case 22050:
                        _sfBandIndexL = _sfBandIndexLTable[3];
                        _sfBandIndexS = _sfBandIndexSTable[3];
                        break;
                    case 24000:
                        _sfBandIndexL = _sfBandIndexLTable[4];
                        _sfBandIndexS = _sfBandIndexSTable[4];
                        break;
                    case 16000:
                        _sfBandIndexL = _sfBandIndexLTable[5];
                        _sfBandIndexS = _sfBandIndexSTable[5];
                        break;

                    case 11025:
                        _sfBandIndexL = _sfBandIndexLTable[6];
                        _sfBandIndexS = _sfBandIndexSTable[6];
                        break;
                    case 12000:
                        _sfBandIndexL = _sfBandIndexLTable[7];
                        _sfBandIndexS = _sfBandIndexSTable[7];
                        break;
                    case 8000:
                        _sfBandIndexL = _sfBandIndexLTable[8];
                        _sfBandIndexS = _sfBandIndexSTable[8];
                        break;
                }

                // precalculate the critical bands per bucket
                int cbL = 0, cbS = 0;
                int next_cbL = _sfBandIndexL[1], next_cbS = _sfBandIndexS[1] * 3;
                for (int i = 0; i < 576; i++)
                {
                    if (i == next_cbL)
                    {
                        ++cbL;
                        next_cbL = _sfBandIndexL[cbL + 1];
                    }
                    if (i == next_cbS)
                    {
                        ++cbS;
                        next_cbS = _sfBandIndexS[cbS + 1] * 3;
                    }
                    _cbLookupL[i] = (byte)cbL;
                    _cbLookupS[i] = (byte)cbS;
                }

                // set up the short block windows
                int idx = 0;
                for (cbS = 0; cbS < 12; cbS++)
                {
                    var width = _sfBandIndexS[cbS + 1] - _sfBandIndexS[cbS];
                    for (int i = 0; i < 3; i++)
                    {
                        for (int j = 0; j < width; j++, idx++)
                        {
                            _cbwLookupS[idx] = (byte)i;
                        }
                    }
                }

                _cbLookupSR = frame.SampleRate;
            }
        }

        #endregion

        #region Scale Factors

        #region Variables

        int[][][] _scalefac = {   // ch, window, cb
                                  new int[][] { new int[13], new int[13], new int[13], new int[23] },
                                  new int[][] { new int[13], new int[13], new int[13], new int[23] }
                              };

        static readonly int[][] _slen = {
                                            new int[] { 0, 0, 0, 0, 3, 1, 1, 1, 2, 2, 2, 3, 3, 3, 4, 4 },
                                            new int[] { 0, 1, 2, 3, 0, 1, 2, 3, 1, 2, 3, 1, 2, 3, 2, 3 }
                                        };

        // Reused scratch for ReadLsfScalefactors so we don't allocate an int[4] and an
        // int[54] on every MPEG-2/2.5 granule. Both are fully cleared at the top of each
        // call, matching the zero-initialised fresh arrays they replaced.
        readonly int[] _lsfSlen = new int[4];
        readonly int[] _lsfScalefacBuf = new int[54];

        static readonly int[][][] _sfbBlockCntTab = {
                                                        new int[][] { new int[] { 6, 5, 5, 5 },   new int[] { 9, 9, 9, 9 },    new int[] { 6, 9, 9, 9 }   },
                                                        new int[][] { new int[] { 6, 5, 7, 3 },   new int[] { 9, 9, 12, 6 },   new int[] { 6, 9, 12, 6 }  },
                                                        new int[][] { new int[] { 11, 10, 0, 0 }, new int[] { 18, 18, 0, 0 },  new int[] { 15, 18, 0, 0 } },
                                                        new int[][] { new int[] { 7, 7, 7, 0 },   new int[] { 12, 12, 12, 0 }, new int[] { 6, 15, 12, 0 } },
                                                        new int[][] { new int[] { 6, 6, 6, 3 },   new int[] { 12, 9, 9, 6 },   new int[] { 6, 12, 9, 6 }  },
                                                        new int[][] { new int[] { 8, 8, 5, 0 },   new int[] { 15, 12, 9, 0 },  new int[] { 6, 18, 9, 0 }  },
                                                    };

        #endregion

        int ReadScalefactors(int gr, int ch)
        {
            var slen0 = _slen[0][_scalefacCompress[gr][ch]];
            var slen1 = _slen[1][_scalefacCompress[gr][ch]];
            int bits;

            int cb = 0;
            if (_blockSplitFlag[gr][ch] && _blockType[gr][ch] == 2)
            {
                if (slen0 > 0)
                {
                    bits = slen0 * 18;

                    if (_mixedBlockFlag[gr][ch])
                    {
                        // mixed has bands 0..7 of long, then 3..11 of short
                        for (; cb < 8; cb++)
                        {
                            _scalefac[ch][3][cb] = _bitRes.GetBits(slen0);
                        }
                        cb = 3;
                        bits -= slen0;  // mixed blocks need slen0 fewer bits
                    }

                    // short / mixed: just read from wherever cb happens to be through 11
                    for (; cb < 6; cb++)
                    {
                        _scalefac[ch][0][cb] = _bitRes.GetBits(slen0);
                        _scalefac[ch][1][cb] = _bitRes.GetBits(slen0);
                        _scalefac[ch][2][cb] = _bitRes.GetBits(slen0);
                    }
                }
                else
                {
                    Array.Clear(_scalefac[ch][3], 0, 8);
                    Array.Clear(_scalefac[ch][0], 0, 6);
                    Array.Clear(_scalefac[ch][1], 0, 6);
                    Array.Clear(_scalefac[ch][2], 0, 6);
                    bits = 0;
                }

                if (slen1 > 0)
                {
                    bits += slen1 * 18;

                    for (cb = 6; cb < 12; cb++)
                    {
                        _scalefac[ch][0][cb] = _bitRes.GetBits(slen1);
                        _scalefac[ch][1][cb] = _bitRes.GetBits(slen1);
                        _scalefac[ch][2][cb] = _bitRes.GetBits(slen1);
                    }
                }
                else
                {
                    Array.Clear(_scalefac[ch][0], 6, 6);
                    Array.Clear(_scalefac[ch][1], 6, 6);
                    Array.Clear(_scalefac[ch][2], 6, 6);
                }
            }
            else
            {
                // long: read if gr == 0, otherwise honor scfsi for the channel
                bits = 0;
                if (gr == 0 || _scfsi[ch][0] == 0)
                {
                    if (slen0 > 0)
                    {
                        bits += slen0 * 6;
                        _scalefac[ch][3][0] = _bitRes.GetBits(slen0);
                        _scalefac[ch][3][1] = _bitRes.GetBits(slen0);
                        _scalefac[ch][3][2] = _bitRes.GetBits(slen0);
                        _scalefac[ch][3][3] = _bitRes.GetBits(slen0);
                        _scalefac[ch][3][4] = _bitRes.GetBits(slen0);
                        _scalefac[ch][3][5] = _bitRes.GetBits(slen0);
                    }
                    else
                    {
                        Array.Clear(_scalefac[ch][3], 0, 6);
                    }
                }
                if (gr == 0 || _scfsi[ch][1] == 0)
                {
                    if (slen0 > 0)
                    {
                        bits += slen0 * 5;
                        _scalefac[ch][3][6] = _bitRes.GetBits(slen0);
                        _scalefac[ch][3][7] = _bitRes.GetBits(slen0);
                        _scalefac[ch][3][8] = _bitRes.GetBits(slen0);
                        _scalefac[ch][3][9] = _bitRes.GetBits(slen0);
                        _scalefac[ch][3][10] = _bitRes.GetBits(slen0);
                    }
                    else
                    {
                        Array.Clear(_scalefac[ch][3], 6, 5);
                    }
                }
                if (gr == 0 || _scfsi[ch][2] == 0)
                {
                    if (slen1 > 0)
                    {
                        bits += slen1 * 5;
                        _scalefac[ch][3][11] = _bitRes.GetBits(slen1);
                        _scalefac[ch][3][12] = _bitRes.GetBits(slen1);
                        _scalefac[ch][3][13] = _bitRes.GetBits(slen1);
                        _scalefac[ch][3][14] = _bitRes.GetBits(slen1);
                        _scalefac[ch][3][15] = _bitRes.GetBits(slen1);
                    }
                    else
                    {
                        Array.Clear(_scalefac[ch][3], 11, 5);
                    }
                }
                if (gr == 0 || _scfsi[ch][3] == 0)
                {
                    if (slen1 > 0)
                    {
                        bits += slen1 * 5;
                        _scalefac[ch][3][16] = _bitRes.GetBits(slen1);
                        _scalefac[ch][3][17] = _bitRes.GetBits(slen1);
                        _scalefac[ch][3][18] = _bitRes.GetBits(slen1);
                        _scalefac[ch][3][19] = _bitRes.GetBits(slen1);
                        _scalefac[ch][3][20] = _bitRes.GetBits(slen1);
                    }
                    else
                    {
                        Array.Clear(_scalefac[ch][3], 16, 5);
                    }
                }
            }

            return bits;
        }

        int ReadLsfScalefactors(int gr, int ch, int chanModeExt)
        {
            var sfc = _scalefacCompress[gr][ch];

            int blockTypeNumber;
            // block type number = 2 if mixed short, 1 if pure short, otherwise 0
            if (_blockType[gr][ch] == 2)
            {
                if (_mixedBlockFlag[gr][ch])
                {
                    blockTypeNumber = 2;
                }
                else
                {
                    blockTypeNumber = 1;
                }
            }
            else
            {
                blockTypeNumber = 0;
            }

            int[] slen = _lsfSlen;
            Array.Clear(slen, 0, 4);
            int blockNumber;
            if ((chanModeExt & 1) == 1 && ch == 1)
            {
                var tsfc = sfc >> 1;
                if (tsfc < 180)
                {
                    slen[0] = tsfc / 36;                    // <= 4, 15
                    slen[1] = (tsfc % 36) / 6;              // <= 5, 31
                    slen[2] = tsfc % 6;                     // <= 5, 31
                    slen[3] = 0;
                    _preflag[gr][ch] = 0;
                    blockNumber = 3;
                }
                else if (tsfc < 244)
                {
                    slen[0] = ((tsfc - 180) % 64) >> 4;     // <= 3, 7
                    slen[1] = ((tsfc - 180) % 16) >> 2;     // <= 3, 7
                    slen[2] = ((tsfc - 180) % 4);           // <= 3, 7
                    slen[3] = 0;
                    _preflag[gr][ch] = 0;
                    blockNumber = 4;
                }
                else if (tsfc < 255)
                {
                    slen[0] = (tsfc - 244) / 3;             // <= 3, 7
                    slen[1] = (tsfc - 244) % 3;             // <= 1, 1
                    slen[2] = 0;
                    slen[3] = 0;
                    _preflag[gr][ch] = 0;
                    blockNumber = 5;
                }
                else
                {
                    blockNumber = 0;
                }
            }
            else
            {
                //   if scalefac_comp < 400
                if (sfc < 400)
                {
                    slen[0] = (sfc >> 4) / 5;               // <= 4, 15
                    slen[1] = (sfc >> 4) % 5;               // <= 4, 15
                    slen[2] = (sfc & 15) >> 2;              // <= 3, 7
                    slen[3] = sfc & 3;                      // <= 3, 7
                    _preflag[gr][ch] = 0;
                    blockNumber = 0;
                }
                else if (sfc < 500)
                {
                    slen[0] = ((sfc - 400) >> 2) / 5;       // <= 4, 15
                    slen[1] = ((sfc - 400) >> 2) % 5;       // <= 4, 15
                    slen[2] = (sfc - 400) & 3;              // <= 3, 7
                    slen[3] = 0;
                    _preflag[gr][ch] = 0;
                    blockNumber = 1;
                }
                else if (sfc < 512)
                {
                    slen[0] = (sfc - 500) / 3;              // <= 3, 7
                    slen[1] = (sfc - 500) % 3;              // <= 2, 3
                    slen[2] = 0;
                    slen[3] = 0;
                    _preflag[gr][ch] = 1;
                    blockNumber = 2;
                }
                else
                {
                    blockNumber = 0;
                }
            }

            // now we populate our buffer...
            var buffer = _lsfScalefacBuf;
            Array.Clear(buffer, 0, 54);

            var k = 0;
            var blkCnt = _sfbBlockCntTab[blockNumber][blockTypeNumber];
            for (int i = 0; i < 4; i++)
            {
                if (slen[i] != 0)
                {
                    for (int j = 0; j < blkCnt[i]; j++, k++)
                    {
                        buffer[k] = _bitRes.GetBits(slen[i]);
                    }
                }
                else
                {
                    k += blkCnt[i];
                }
            }

            // now that we have that done, let's assign our scalefactors
            k = 0;
            int sfb = 0;
            if (_blockSplitFlag[gr][ch] && _blockType[gr][ch] == 2)
            {
                if (_mixedBlockFlag[gr][ch])
                {
                    for (; sfb < 8; sfb++)
                    {
                        _scalefac[ch][3][sfb] = buffer[k++];
                    }
                    sfb = 3;
                }

                for (; sfb < 12; sfb++)
                {
                    for (int window = 0; window < 3; window++)
                    {
                        _scalefac[ch][window][sfb] = buffer[k++];
                    }
                }
                _scalefac[ch][0][12] = 0;
                _scalefac[ch][1][12] = 0;
                _scalefac[ch][2][12] = 0;
            }
            else
            {
                for (; sfb < 21; sfb++)
                {
                    _scalefac[ch][3][sfb] = buffer[k++];
                }
                _scalefac[ch][3][22] = 0;
            }

            return slen[0] * blkCnt[0] + slen[1] * blkCnt[1] + slen[2] * blkCnt[2] + slen[3] * blkCnt[3];
        }

        #endregion

        #region Huffman & Dequantize

        #region Variables

        float[][] _samples = { new float[SSLIMIT * SBLIMIT + 3], new float[SSLIMIT * SBLIMIT + 3] };

        static readonly int[] PRETAB = { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 3, 3, 3, 2, 0 };

        static readonly float[] POW2_TAB =
        {
            1.000000000000000E-00f, 7.071067811865470E-01f, 5.000000000000000E-01f, 3.535533905932740E-01f, 2.500000000000000E-01f, 1.767766952966370E-01f, 1.250000000000000E-01f, 8.838834764831840E-02f,
            6.250000000000000E-02f, 4.419417382415920E-02f, 3.125000000000000E-02f, 2.209708691207960E-02f, 1.562500000000000E-02f, 1.104854345603980E-02f, 7.812500000000000E-03f, 5.524271728019900E-03f,
            3.906250000000000E-03f, 2.762135864009950E-03f, 1.953125000000000E-03f, 1.381067932004980E-03f, 9.765625000000000E-04f, 6.905339660024880E-04f, 4.882812500000000E-04f, 3.452669830012440E-04f,
            2.441406250000000E-04f, 1.726334915006220E-04f, 1.220703125000000E-04f, 8.631674575031100E-05f, 6.103515625000000E-05f, 4.315837287515550E-05f, 3.051757812500000E-05f, 2.157918643757770E-05f,
            1.525878906250000E-05f, 1.078959321878890E-05f, 7.629394531250000E-06f, 5.394796609394440E-06f, 3.814697265625000E-06f, 2.697398304697220E-06f, 1.907348632812500E-06f, 1.348699152348610E-06f,
            9.536743164062500E-07f, 6.743495761743050E-07f, 4.768371582031250E-07f, 3.371747880871520E-07f, 2.384185791015620E-07f, 1.685873940435760E-07f, 1.192092895507810E-07f, 8.429369702178800E-08f,
            5.960464477539060E-08f, 4.214684851089410E-08f, 2.980232238769530E-08f, 2.107342425544710E-08f, 1.490116119384770E-08f, 1.053671212772350E-08f, 7.450580596923830E-09f, 5.268356063861760E-09f,
            3.725290298461910E-09f, 2.634178031930880E-09f, 1.862645149230960E-09f, 1.317089015965440E-09f, 9.313225746154790E-10f, 6.585445079827190E-10f, 4.656612873077390E-10f, 3.292722539913600E-10f,
        };

        #endregion

        void ReadSamples(int sfBits, int gr, int ch)
        {
            int region1Start, region2Start;
            if (_blockSplitFlag[gr][ch] && _blockType[gr][ch] == 2)
            {
                region1Start = 36;
                region2Start = 576;
            }
            else
            {
                region1Start = _sfBandIndexL[_regionAddress1[gr][ch] + 1];
                region2Start = _sfBandIndexL[Math.Min(_regionAddress1[gr][ch] + _regionAddress2[gr][ch] + 2, 22)];
            }

            var part3end = _bitRes.BitsRead - sfBits + _part23Length[gr][ch];

            int idx = 0, h = _tableSelect[gr][ch][0];

            // bigvalues section
            int bigValueCount = _bigValues[gr][ch] * 2;
            float x, y;
            while (idx < bigValueCount && idx < region1Start)
            {
                Huffman.Decode(_bitRes, h, out x, out y);
                _samples[ch][idx] = Dequantize(idx, x, gr, ch); ++idx;
                _samples[ch][idx] = Dequantize(idx, y, gr, ch); ++idx;
            }
            h = _tableSelect[gr][ch][1];
            while (idx < bigValueCount && idx < region2Start)
            {
                Huffman.Decode(_bitRes, h, out x, out y);
                _samples[ch][idx] = Dequantize(idx, x, gr, ch); ++idx;
                _samples[ch][idx] = Dequantize(idx, y, gr, ch); ++idx;
            }
            h = _tableSelect[gr][ch][2];
            while (idx < bigValueCount)
            {
                Huffman.Decode(_bitRes, h, out x, out y);
                _samples[ch][idx] = Dequantize(idx, x, gr, ch); ++idx;
                _samples[ch][idx] = Dequantize(idx, y, gr, ch); ++idx;
            }

            // count1 section
            h = _count1TableSelect[gr][ch] + 32;

            float v, w;
            // - 3 to ensure that we never get an out of range exception
            while (part3end > _bitRes.BitsRead && idx < SBLIMIT * SSLIMIT - 3)
            {
                Huffman.Decode(_bitRes, h, out x, out y, out v, out w);
                _samples[ch][idx] = Dequantize(idx, v, gr, ch); ++idx;
                _samples[ch][idx] = Dequantize(idx, w, gr, ch); ++idx;
                _samples[ch][idx] = Dequantize(idx, x, gr, ch); ++idx;
                _samples[ch][idx] = Dequantize(idx, y, gr, ch); ++idx;
            }

            // adjust the bit stream if we're off somehow
            if (_bitRes.BitsRead > part3end)
            {
                _bitRes.RewindBits((int)(_bitRes.BitsRead - part3end));

                idx -= 4;
                if (idx < 0) idx = 0;
            }

            if (_bitRes.BitsRead < part3end)
            {
                _bitRes.SkipBits((int)(part3end - _bitRes.BitsRead));
            }

            // zero out the highest samples (defined as 0 in the standard)
            if (idx < SBLIMIT * SSLIMIT)
            {
                Array.Clear(_samples[ch], idx, SBLIMIT * SSLIMIT + 3 - idx);
            }
        }

        float Dequantize(int idx, float val, int gr, int ch)
        {
            if (val != 0f)
            {
                int cb, window;

                if (_blockSplitFlag[gr][ch] && _blockType[gr][ch] == 2 && !(_mixedBlockFlag[gr][ch] && idx < _sfBandIndexL[8]))
                {
                    // short / mixed short section
                    cb = _cbLookupS[idx];
                    window = _cbwLookupS[idx];

                    return val * _globalGain[gr][ch] * POW2_TAB[(int)(-2 * (_subblockGain[gr][ch][window] - (_scalefacScale[gr][ch] * _scalefac[ch][window][cb])))];
                }
                else
                {
                    // long / mixed long section
                    cb = _cbLookupL[idx];

                    return val * _globalGain[gr][ch] * POW2_TAB[(int)(2 * _scalefacScale[gr][ch] * (_scalefac[ch][3][cb] + _preflag[gr][ch] * PRETAB[cb]))];
                }

            }
            return 0f;
        }

        #endregion

        #region Stereo

        #region Variables

        static readonly float[][] _isRatio = {
                                                 new float[] { 0f, 0.211324865405187f, 0.366025403784439f, 0.5f, 0.633974596215561f, 0.788675134594813f, 1f },
                                                 new float[] { 1f, 0.788675134594813f, 0.633974596215561f, 0.5f, 0.366025403784439f, 0.211324865405187f, 0f }
                                             };

        static readonly float[][][] _lsfRatio = {   // sfc%2, ch, isPos
                                                    new float[][]
                                                    {
                                                        new float[] { 1f, 0.840896415256f, 1f, 0.707106781190391f, 1f, 0.594603557506209f, 1f, 0.500000000005436f, 1f, 0.420448207632571f, 1f, 0.353553390599039f, 1f, 0.297301778756337f, 1f, 0.250000000005436f, 1f, 0.210224103818571f, 1f, 0.176776695301441f, 1f, 0.148650889379784f, 1f, 0.125000000004077f, 1f, 0.105112051910428f, 1f, 0.0883883476516816f, 1f, 0.0743254446907002f, 1f, 0.0625000000027179f },
                                                        new float[] { 1f, 1f, 0.840896415256f, 1f, 0.707106781190391f, 1f, 0.594603557506209f, 1f, 0.500000000005436f, 1f, 0.420448207632571f, 1f, 0.353553390599039f, 1f, 0.297301778756337f, 1f, 0.250000000005436f, 1f, 0.210224103818571f, 1f, 0.176776695301441f, 1f, 0.148650889379784f, 1f, 0.125000000004077f, 1f, 0.105112051910428f, 1f, 0.0883883476516816f, 1f, 0.0743254446907002f, 1f },
                                                    },
                                                    new float[][]
                                                    {
                                                        new float[] { 1f, 0.707106781188f, 1f, 0.500000000002054f, 1f, 0.353553390595452f, 1f, 0.250000000002054f, 1f, 0.176776695298452f, 1f, 0.125000000001541f, 1f, 0.0883883476495893f, 1f, 0.062500000001027f, 1f, 0.0441941738249762f, 1f, 0.0312500000006419f, 1f, 0.0220970869125789f, 1f, 0.0156250000003851f, 1f, 0.0110485434563348f, 1f, 0.00781250000022466f, 1f, 0.00552427172819011f, 1f, 0.00390625000012838f },
                                                        new float[] { 1f, 1f, 0.707106781188f, 1f, 0.500000000002054f, 1f, 0.353553390595452f, 1f, 0.250000000002054f, 1f, 0.176776695298452f, 1f, 0.125000000001541f, 1f, 0.0883883476495893f, 1f, 0.062500000001027f, 1f, 0.0441941738249762f, 1f, 0.0312500000006419f, 1f, 0.0220970869125789f, 1f, 0.0156250000003851f, 1f, 0.0110485434563348f, 1f, 0.00781250000022466f, 1f, 0.00552427172819011f, 1f },
                                                    },
                                                };

        #endregion

        void Stereo(MpegChannelMode channelMode, int chanModeExt, int gr, bool lsf)
        {
            // do the stereo decoding as needed...  This really only applies in two cases:
            //  1) Joint Stereo and one (or both) of the extensions are enabled, or
            //  2) We're doing a downmix to mono

            if (channelMode == MpegChannelMode.JointStereo && chanModeExt != 0)
            {
                var midSide = (chanModeExt & 0x2) == 2;

                if ((chanModeExt & 0x1) == 1)
                {
                    // do the intensity stereo processing

                    #region Common Processing

                    // find the highest sample index with a value in channel 1
                    //   - now each step only has to start from there
                    int lastValueIdx = -1;
                    for (int i = SBLIMIT * SSLIMIT - (SBLIMIT + 1); i >= 0; i--)
                    {
                        if (_samples[1][i] != 0f)
                        {
                            lastValueIdx = i;
                            break;
                        }
                    }

                    // figure up which passes we'll need and for which ranges
                    int lEnd = -1, sStart = -1;
                    if (_blockSplitFlag[gr][0] && _blockType[gr][0] == 2)
                    {
                        if (_mixedBlockFlag[gr][0])
                        {
                            // 0 through 8 of long, then 3 through 12 of short
                            if (lastValueIdx < _sfBandIndexL[8])
                            {
                                lEnd = 8;
                            }
                            sStart = 3;
                        }
                        else
                        {
                            // 0 through 12 of short
                            sStart = 0;
                        }
                    }
                    else
                    {
                        // 0 through 21 of long
                        lEnd = 21;
                    }

                    #endregion

                    #region Long Processing

                    // long processing is far simpler than short...  just process from the start of the scalefactor band after the last non-zero sample
                    // we also don't have to mess with "finding" again; it was done above
                    var sfb = 0;
                    if (lastValueIdx > -1)
                    {
                        sfb = _cbLookupL[lastValueIdx] + 1;
                    }

                    // make sure we do the mid/side processing on the lower bands (if needed)
                    if (sfb > 0 && sStart == -1)
                    {
                        if (midSide)
                        {
                            ApplyMidSide(0, _sfBandIndexL[sfb]);
                        }
                        else
                        {
                            ApplyFullStereo(0, _sfBandIndexL[sfb]);
                        }
                    }

                    // now process the intensity bands
                    for (; sfb < lEnd; sfb++)
                    {
                        var i = _sfBandIndexL[sfb];
                        var width = _sfBandIndexL[sfb + 1] - _sfBandIndexL[sfb];
                        var isPos = _scalefac[1][3][sfb];
                        if (isPos >= 7)
                        {
                            if (midSide)
                            {
                                ApplyMidSide(i, width);
                            }
                            else
                            {
                                ApplyFullStereo(i, width);
                            }
                        }
                        else if (lsf)
                        {
                            ApplyLsfIStereo(i, width, isPos, _scalefacCompress[gr][0]);
                        }
                        else
                        {
                            ApplyIStereo(i, width, isPos);
                        }
                    }

                    if (sStart <= -1)
                    {
                        // do final long processing
                        var isPos = _scalefac[1][3][20];
                        if (isPos >= 7)
                        {
                            if (midSide)
                            {
                                ApplyMidSide(_sfBandIndexL[21], 576 - _sfBandIndexL[21]);
                            }
                            else
                            {
                                ApplyFullStereo(_sfBandIndexL[21], 576 - _sfBandIndexL[21]);
                            }
                        }
                        else if (lsf)
                        {
                            ApplyLsfIStereo(_sfBandIndexL[21], 576 - _sfBandIndexL[21], isPos, _scalefacCompress[gr][0]);
                        }
                        else
                        {
                            ApplyIStereo(_sfBandIndexL[21], 576 - _sfBandIndexL[21], isPos);
                        }
                    }

                    #endregion

                    #region Short Processing

                    // short processing requires that each window be looked at separately... they are interleaved, so it gets really interesting...
                    // on the plus side, whichever window the {lastValueIdx} is in is already found... :)
                    else
                    {
                        // find where each window starts intensity processing
                        var sSfb = new int[] { -1, -1, -1 };
                        int window;
                        if (lastValueIdx > -1)
                        {
                            sfb = _cbLookupS[lastValueIdx];
                            window = _cbwLookupS[lastValueIdx];
                            sSfb[window] = sfb;
                        }
                        else
                        {
                            sfb = 12;
                            window = 3; // NB: 3 is correct!
                        }

                        window = (window - 1) % 3;
                        for (; sfb >= sStart && window >= 0; window = (window - 1) % 3)
                        {
                            if (sSfb[window] != -1)
                            {
                                if (sSfb[0] != -1 && sSfb[1] != -1 && sSfb[2] != -1)
                                {
                                    break;
                                }
                                continue;
                            }

                            var width = _sfBandIndexS[sfb + 1] - _sfBandIndexS[sfb];
                            var i = _sfBandIndexS[sfb] * 3 + width * (window + 1);

                            while (--width >= -1)
                            {
                                if (_samples[1][--i] != 0f)
                                {
                                    sSfb[window] = sfb;
                                    break;
                                }
                            }

                            if (window == 0)
                            {
                                --sfb;
                            }
                        }

                        // now apply the intensity processing for each window & scalefactor band
                        sfb = sStart;
                        for (; sfb < 12; sfb++)
                        {
                            var width = _sfBandIndexS[sfb + 1] - _sfBandIndexS[sfb];
                            var i = _sfBandIndexS[sfb] * 3;

                            for (window = 0; window < 3; window++)
                            {
                                if (sfb > sSfb[window])
                                {
                                    var isPos = _scalefac[1][window][sfb];
                                    if (isPos >= 7)
                                    {
                                        if (midSide)
                                        {
                                            ApplyMidSide(i, width);
                                        }
                                        else
                                        {
                                            ApplyFullStereo(i, width);
                                        }
                                    }
                                    else if (lsf)
                                    {
                                        ApplyLsfIStereo(i, width, isPos, _scalefacCompress[gr][0]);
                                    }
                                    else
                                    {
                                        ApplyIStereo(i, width, isPos);
                                    }
                                }
                                else if (midSide)
                                {
                                    ApplyMidSide(i, width);
                                }
                                else
                                {
                                    ApplyFullStereo(i, width);
                                }

                                i += width;
                            }
                        }

                        // do final short processing
                        var finalWidth = _sfBandIndexS[13] - _sfBandIndexS[12];
                        for (window = 0; window < 3; window++)
                        {
                            var isPos = _scalefac[1][window][11];
                            if (isPos >= 7)
                            {
                                if (midSide)
                                {
                                    ApplyMidSide(_sfBandIndexS[11] * 3 + finalWidth * window, finalWidth);
                                }
                                else
                                {
                                    ApplyFullStereo(_sfBandIndexS[11] * 3 + finalWidth * window, finalWidth);
                                }
                            }
                            else if (lsf)
                            {
                                ApplyLsfIStereo(_sfBandIndexS[11] * 3 + finalWidth * window, finalWidth, isPos, _scalefacCompress[gr][0]);
                            }
                            else
                            {
                                ApplyIStereo(_sfBandIndexS[11] * 3 + finalWidth * window, finalWidth, isPos);
                            }
                        }
                    }

                    #endregion
                }
                else if (midSide)
                {
                    // just do mid/side processing for everything
                    ApplyMidSide(0, SBLIMIT * SSLIMIT);
                }
                else
                {
                    // this is a no-op most of the time
                    ApplyFullStereo(0, SSLIMIT * SBLIMIT);
                }
            }
            else if (_channels != 1)
            {
                // this is a no-op most of the time
                ApplyFullStereo(0, SSLIMIT * SBLIMIT);
            }
        }

        void ApplyIStereo(int i, int sb, int isPos)
        {
            if (StereoMode == StereoMode.DownmixToMono)
            {
                for (; sb > 0; sb--, i++)
                {
                    _samples[0][i] /= 2f; // scale appropriately
                }
            }
            else
            {
                var ratio0 = _isRatio[0][isPos];
                var ratio1 = _isRatio[1][isPos];
                for (; sb > 0; sb--, i++)
                {
                    _samples[1][i] = _samples[0][i] * ratio1;
                    _samples[0][i] *= ratio0;
                }
            }
        }

        void ApplyLsfIStereo(int i, int sb, int isPos, int scalefacCompress)
        {
            var k0 = _lsfRatio[scalefacCompress % 2][0][isPos];
            var k1 = _lsfRatio[scalefacCompress % 2][1][isPos];
            if (StereoMode == NLayer.StereoMode.DownmixToMono)
            {
                var ratio = 1 / (k0 + k1);
                for (; sb > 0; sb--, i++)
                {
                    _samples[0][i] *= ratio;
                }
            }
            else
            {
                for (; sb > 0; sb--, i++)
                {
                    _samples[1][i] = _samples[0][i] * k1;
                    _samples[0][i] *= k0;
                }
            }
        }

        void ApplyMidSide(int i, int sb)
        {
            if (StereoMode == StereoMode.DownmixToMono)
            {
                for (; sb > 0; sb--, i++)
                {
                    _samples[0][i] *= 0.707106781f; // scale appropriately
                }
            }
            else
            {
                for (; sb > 0; sb--, i++)
                {
                    // apply the mid/side
                    var a = _samples[0][i];
                    var b = _samples[1][i];
                    _samples[0][i] = (a + b) * 0.707106781f;
                    _samples[1][i] = (a - b) * 0.707106781f;
                }
            }
        }

        void ApplyFullStereo(int i, int sb)
        {
            if (StereoMode == NLayer.StereoMode.DownmixToMono)
            {
                for (; sb > 0; sb--, i++)
                {
                    _samples[0][i] = (_samples[0][i] + _samples[1][i]) / 2f;
                }
            }
        }

        #endregion

        #region Reorder

        #region Variables

        float[] _reorderBuf = new float[SBLIMIT * SSLIMIT];

        #endregion

        void Reorder(float[] buf, bool mixedBlock)
        {
            // reorder into _reorderBuf, then copy back
            int sfb = 0;

            if (mixedBlock)
            {
                // mixed... copy the first two bands and reorder the rest
                Array.Copy(buf, 0, _reorderBuf, 0, SSLIMIT * 2);

                sfb = 3;
            }

            while (sfb < 13)
            {
                int sfb_start = _sfBandIndexS[sfb];
                int sfb_lines = _sfBandIndexS[sfb + 1] - sfb_start;

                for (int window = 0; window < 3; window++)
                {
                    for (int freq = 0; freq < sfb_lines; freq++)
                    {
                        var src_line = sfb_start * 3 + window * sfb_lines + freq;
                        var des_line = (sfb_start * 3) + window + (freq * 3);
                        _reorderBuf[des_line] = buf[src_line];
                    }
                }

                ++sfb;
            }

            Array.Copy(_reorderBuf, buf, SSLIMIT * SBLIMIT);
        }

        #endregion

        #region Anti-Alias

        #region Variables

        static readonly float[] _scs = {
                                        0.85749292571254400f,  0.88174199731770500f,  0.94962864910273300f,  0.98331459249179000f,
                                        0.99551781606758600f,  0.99916055817814800f,  0.99989919524444700f,  0.99999315507028000f,
                                       };

        static readonly float[] _sca = {
                                       -0.51449575542752700f, -0.47173196856497200f, -0.31337745420390200f, -0.18191319961098100f,
                                       -0.09457419252642070f, -0.04096558288530410f, -0.01419856857247120f, -0.00369997467376004f,
                                       };

        #endregion

        void AntiAlias(float[] buf, bool mixedBlock)
        {
            int sblim;
            if (mixedBlock)
            {
                sblim = 1;
            }
            else
            {
                sblim = SBLIMIT - 1;
            }

            for (int sb = 0, offset = 0; sb < sblim; sb++, offset += SSLIMIT)
            {
                for (int ss = 0, buOfs = offset + SSLIMIT - 1, bdOfs = offset + SSLIMIT; ss < 8; ss++, buOfs--, bdOfs++)
                {
                    var bu = buf[buOfs];
                    var bd = buf[bdOfs];
                    buf[buOfs] = (bu * _scs[ss]) - (bd * _sca[ss]);
                    buf[bdOfs] = (bd * _scs[ss]) + (bu * _sca[ss]);
                }
            }
        }

        #endregion

        #region Frequency Inversion

        void FrequencyInversion(float[] buf)
        {
            for (int ss = 1; ss < SSLIMIT; ss += 2)
            {
                for (int sb = 1; sb < SBLIMIT; sb += 2)
                {
                    buf[sb * SSLIMIT + ss] = -buf[sb * SSLIMIT + ss];
                }
            }
        }

        #endregion

        #region Inverse Polyphase

        #region Variables

        float[] _polyPhase = new float[SBLIMIT];

        #endregion

        // Layer III interleaves the samples, so we have to make them linear again
        void InversePolyphase(float[] buf, int ch, int ofs, float[] outBuf)
        {
            for (int ss = 0; ss < SSLIMIT; ss++, ofs += SBLIMIT)
            {
                for (int sb = 0; sb < SBLIMIT; sb++)
                {
                    _polyPhase[sb] = buf[sb * SSLIMIT + ss];
                }

                base.InversePolyPhase(ch, _polyPhase);
                Array.Copy(_polyPhase, 0, outBuf, ofs, SBLIMIT);
            }
        }

        #endregion
    }
}

// ---- Decoder/MpegFrame.cs ----
namespace NLayer.Decoder
{
    class MpegFrame : FrameBase, IMpegFrame
    {
        static readonly int[][][] _bitRateTable =
        {
            new int[][]
            {
                new int[] { 0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448 },
                new int[] { 0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384 },
                new int[] { 0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320 }
            },
            new int[][]
            {
                new int[] { 0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256 },
                new int[] { 0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160 },
                new int[] { 0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160 }
            },
        };

        internal static MpegFrame TrySync(uint syncMark)
        {
            if ((syncMark & 0xFFE00000) == 0xFFE00000   // frame sync
             && (syncMark & 0x00180000) != 0x00080000   // MPEG version != reserved
             && (syncMark & 0x00060000) != 0x00000000   // layer version != reserved
             && (syncMark & 0x0000F000) != 0x0000F000   // bitrate != bad
             && (syncMark & 0x00000C00) != 0x00000C00   // sample rate != reserved
               )
            {
                // now check the stereo modes
                switch ((syncMark >> 4) & 0xF)
                {
                    case 0x0:   // stereo
                    case 0x4:   // joint stereo
                    case 0x5:   // "
                    case 0x6:   // "
                    case 0x7:   // "
                    case 0x8:   // dual channel
                    case 0xC:   // mono
                        return new MpegFrame { _syncBits = (int)syncMark };
                }
            }

            return null;
        }

        // base: 2xIntPtr, 1x8, 1x4
        // total: 3xIntPtr, 4x8, 4x4
        // Long Mode: 72 bytes per instance
        // Prot Mode: 60 bytes per instance

        // IntPtr
        internal MpegFrame Next;
        // 4
        internal int Number;

        // 4
        int _syncBits;

        // 8
        int _readOffset, _bitsRead;
        // 8
        ulong _bitBucket = 0UL;
        // 8
        long _offset;
        // 4
        bool _isMuted;

        MpegFrame()
        {

        }

        protected override int Validate()
        {
            // TrySync has already validated version, layer, bitrate, and samplerate

            // if layer2, we have to verify the channel mode is valid for the bitrate selected
            if (Layer == MpegLayer.LayerII)
            {
                switch (BitRate)
                {
                    case 32000:
                    case 48000:
                    case 56000:
                    case 80000:
                        // don't allow anything except mono
                        if (ChannelMode != MpegChannelMode.Mono) return -1;
                        break;
                    case 224000:
                    case 256000:
                    case 320000:
                    case 384000:
                        // don't allow mono
                        if (ChannelMode == MpegChannelMode.Mono) return -1;
                        break;
                }
            }

            // calculate the frame's length
            int frameSize;
            if (BitRateIndex > 0)
            {
                if (Layer == MpegLayer.LayerI)
                {
                    frameSize = (12 * BitRate / SampleRate + Padding) * 4;
                }
                else
                {
                    // SampleCount/8 is 144 for MPEG-1 Layer II/III and Layer II generally,
                    // but 72 for MPEG-2/2.5 Layer III (576 samples per frame). Using a
                    // hard-coded 144 doubled the frame length for MPEG-2/2.5 Layer III,
                    // desyncing the parser and producing garbled output (see issues #10/#43/#33).
                    frameSize = SampleCount / 8 * BitRate / SampleRate + Padding;
                }
            }
            else
            {
                // "free" frame...  we have to calculate it later
                frameSize = _readOffset + GetSideDataSize() + Padding; // we know the frame will be at least this big...
            }

            // now check the crc if one is present
            if (HasCrc)
            {
                // prep for CRC reading
                _readOffset = 4 + (HasCrc ? 2 : 0);

                // check the CRC
                if (!ValidateCRC())
                {
                    // mute this frame
                    _isMuted = true;
                    return 6;   // header + crc...  force the reader to re-sync
                }
            }

            // prep for reading
            Reset();

            // finally, let our caller know how big this frame is (including the sync header)
            return frameSize;
        }

        internal int GetSideDataSize()
        {
            switch (Layer)
            {
                case MpegLayer.LayerI:
                    if (ChannelMode == MpegChannelMode.Mono)
                    {
                        // mono
                        return 16;
                    }
                    else if (ChannelMode == MpegChannelMode.Stereo || ChannelMode == MpegChannelMode.DualChannel)
                    {
                        // full stereo / dual channel
                        return 32;
                    }
                    else
                    {
                        // joint stereo...  ugh...
                        switch (ChannelModeExtension)
                        {
                            case 0:
                                return 18;
                            case 1:
                                return 20;
                            case 2:
                                return 22;
                            case 3:
                                return 24;
                        }
                    }
                    break;
                case MpegLayer.LayerII:
                    return 0;
                case MpegLayer.LayerIII:
                    if (ChannelMode == MpegChannelMode.Mono && Version >= MpegVersion.Version2)
                    {
                        return 9;
                    }
                    else if (ChannelMode != MpegChannelMode.Mono && Version < MpegVersion.Version2)
                    {
                        return 32;
                    }
                    else
                    {
                        return 17;
                    }
            }

            return 0;
        }

        bool ValidateCRC()
        {
            var crc = 0xFFFFU;

            // process the common bits...
            UpdateCRC(_syncBits, 16, ref crc);

            var apply = false;
            switch (Layer)
            {
                case MpegLayer.LayerI:
                    apply = LayerIDecoder.GetCRC(this, ref crc);
                    break;
                case MpegLayer.LayerII:
                    apply = LayerIIDecoder.GetCRC(this, ref crc);
                    break;
                case MpegLayer.LayerIII:
                    apply = LayerIIIDecoder.GetCRC(this, ref crc);
                    break;
            }

            if (apply)
            {
                var checkCrc = ReadByte(4) << 8 | ReadByte(5);
                return checkCrc == crc;
            }

            return true;
        }

        static internal void UpdateCRC(int data, int length, ref uint crc)
        {
            var masking = 1U << length;
            while ((masking >>= 1) != 0)
            {
                var carry = crc & 0x8000;
                crc <<= 1;
                if ((carry == 0) ^ ((data & masking) == 0))
                {
                    crc ^= 0x8005;
                }
            }
            crc &= 0xFFFF;
        }

        internal VBRInfo ParseVBR()
        {
            var buf = new byte[4];

            // Xing first
            int offset;
            if (Version == MpegVersion.Version1 && ChannelMode != MpegChannelMode.Mono)
            {
                offset = 32 + 4;
            }
            else if (Version > MpegVersion.Version1 && ChannelMode == MpegChannelMode.Mono)
            {
                offset = 9 + 4;
            }
            else
            {
                offset = 17 + 4;
            }

            if (Read(offset, buf) != 4) return null;
            if (buf[0] == 'X' && buf[1] == 'i' && buf[2] == 'n' && buf[3] == 'g'
             || buf[0] == 'I' && buf[1] == 'n' && buf[2] == 'f' && buf[3] == 'o')
            {
                return ParseXing(offset + 4);
            }

            // then VBRI (kinda rare)
            if (Read(36, buf) != 4) return null;
            if (buf[0] == 'V' && buf[1] == 'B' && buf[2] == 'R' && buf[3] == 'I')
            {
                return ParseVBRI();
            }

            return null;
        }

        VBRInfo ParseXing(int offset)
        {
            VBRInfo info = new VBRInfo();
            info.Channels = Channels;
            info.SampleRate = SampleRate;
            info.SampleCount = SampleCount;

            var buf = new byte[100];
            if (Read(offset, buf, 0, 4) != 4) return null;
            offset += 4;

            var flags = buf[0] << 24 | buf[1] << 16 | buf[2] << 8 | buf[3];

            // frame count
            if ((flags & 0x1) != 0)
            {
                if (Read(offset, buf, 0, 4) != 4) return null;
                offset += 4;
                info.VBRFrames = buf[0] << 24 | buf[1] << 16 | buf[2] << 8 | buf[3];
            }

            // byte count
            if ((flags & 0x2) != 0)
            {
                if (Read(offset, buf, 0, 4) != 4) return null;
                offset += 4;
                info.VBRBytes = buf[0] << 24 | buf[1] << 16 | buf[2] << 8 | buf[3];
            }

            // TOC
            if ((flags & 0x4) != 0)
            {
                // we're not using the TOC, so just discard it
                if (Read(offset, buf) != 100) return null;
                offset += 100;
            }

            // scale
            if ((flags & 0x8) != 0)
            {
                if (Read(offset, buf, 0, 4) != 4) return null;
                offset += 4;
                info.VBRQuality = buf[0] << 24 | buf[1] << 16 | buf[2] << 8 | buf[3];
            }

            // now look for a LAME header (note: if it isn't found, it doesn't fail the VBR parse)
            do
            {
                // LAME tag is 9 bytes identifier + 27 bytes of data = 36 bytes total
                // We need at least 24 bytes to reach the delay/padding field
                if (Read(offset, buf, 0, 24) != 24) break;

                // "LAME" identifier (first 4 bytes)
                if (buf[0] != 'L' || buf[1] != 'A' || buf[2] != 'M' || buf[3] != 'E') break;

                // Info tag revision (high nibble of byte 9): only 0 and 1 are valid
                if ((buf[9] & 0xF0) > 0x10) break;

                // Encoder delay and end padding are packed into bytes 21-23:
                //   encoder_delay  = high 12 bits
                //   end_padding    = low  12 bits
                info.EncoderDelay   = (buf[21] << 4) | (buf[22] >> 4);
                info.EncoderPadding = ((buf[22] & 0x0F) << 8) | buf[23];
            } while (false);

            return info;
        }

        VBRInfo ParseVBRI()
        {
            VBRInfo info = new VBRInfo();
            info.Channels = Channels;
            info.SampleRate = SampleRate;
            info.SampleCount = SampleCount;

            // VBRI is "fixed" size...  Yay. :)
            var buf = new byte[26];
            if (Read(36, buf) != 26) return null;

            // Version
            var version = buf[4] << 8 | buf[5];

            // Delay
            info.VBRDelay = buf[6] << 8 | buf[7];

            // Quality
            info.VBRQuality = buf[8] << 8 | buf[9];

            // Bytes
            info.VBRBytes = buf[10] << 24 | buf[11] << 16 | buf[12] << 8 | buf[13];

            // Frames
            info.VBRFrames = buf[14] << 24 | buf[15] << 16 | buf[16] << 8 | buf[17];

            // TOC
            // entries
            var tocEntries = buf[18] << 8 | buf[19];
            var tocScale = buf[20] << 8 | buf[21];
            var tocEntrySize = buf[22] << 8 | buf[23];
            var tocFramesPerEntry = buf[24] << 8 | buf[25];
            var tocSize = tocEntries * tocEntrySize;

            var toc = new byte[tocSize];
            if (Read(62, toc) != tocSize) return null;

            return info;
        }

        public int FrameLength
        {
            get { return base.Length; }
        }

        public MpegVersion Version
        {
            get
            {
                switch ((_syncBits >> 19) & 3)
                {
                    case 0:
                        return MpegVersion.Version25;
                    case 2:
                        return MpegVersion.Version2;
                    case 3:
                        return MpegVersion.Version1;
                }
                return MpegVersion.Unknown;
            }
        }
        public MpegLayer Layer
        {
            get
            {
                // the order is backwards, and "0" is invalid
                return (MpegLayer)((4 - ((_syncBits >> 17) & 3)) % 4);
            }
        }
        public bool HasCrc
        {
            get { return (_syncBits & 0x10000) == 0; }
        }
        public int BitRate
        {
            get
            {
                if (BitRateIndex > 0)
                {
                    return _bitRateTable[(int)Version / 10 - 1][(int)Layer - 1][BitRateIndex] * 1000;
                }
                else
                {
                    // bitrate is always an even multiple of 1000, so round
                    return ((((FrameLength * 8) * SampleRate) / SampleCount + 499) + 500) / 1000 * 1000;
                }
            }
        }
        public int BitRateIndex
        {
            get { return (_syncBits >> 12) & 0xF; }
        }
        public int SampleRate
        {
            get
            {
                int sr;
                switch (SampleRateIndex)
                {
                    case 0: sr = 44100; break;
                    case 1: sr = 48000; break;
                    case 2: sr = 32000; break;
                    default: sr = 0; break;
                }
                if (Version > MpegVersion.Version1)
                {
                    if (Version == MpegVersion.Version25)
                    {
                        sr /= 4;
                    }
                    else
                    {
                        sr /= 2;
                    }
                }
                return sr;
            }
        }
        public int SampleRateIndex
        {
            get { return (_syncBits >> 10) & 0x3; }
        }
        private int Padding
        {
            get { return (_syncBits >> 9) & 0x1; }
        }
        public MpegChannelMode ChannelMode
        {
            get { return (MpegChannelMode)((_syncBits >> 6) & 0x3); }
        }
        public int ChannelModeExtension
        {
            get { return (_syncBits >> 4) & 0x3; }
        }
        internal int Channels
        {
            get { return (ChannelMode == MpegChannelMode.Mono ? 1 : 2); }
        }
        public bool IsCopyrighted
        {
            get { return (_syncBits & 0x8) == 0x8; }
        }
        internal bool IsOriginal
        {
            get { return (_syncBits & 0x4) == 0x4; }
        }
        internal int EmphasisMode
        {
            get { return (_syncBits & 0x3); }
        }
        public bool IsCorrupted
        {
            get { return _isMuted; }
        }

        public int SampleCount
        {
            get
            {
                if (Layer == MpegLayer.LayerI) return 384;
                if (Layer == MpegLayer.LayerIII && Version > MpegVersion.Version1) return 576;
                return 1152;
            }
        }
        internal long SampleOffset
        {
            get { return _offset; }
            set { _offset = value; }
        }


        public void Reset()
        {
            _readOffset = 4 + (HasCrc ? 2 : 0);
            _bitBucket = 0UL;
            _bitsRead = 0;
        }

        public int ReadBits(int bitCount)
        {
            if (bitCount < 1 || bitCount > 32) throw new ArgumentOutOfRangeException("bitCount");
            if (_isMuted) return 0;

            while (_bitsRead < bitCount)
            {
                var b = ReadByte(_readOffset);
                if (b == -1) throw new System.IO.EndOfStreamException();
                
                ++_readOffset;
                
                _bitBucket <<= 8;
                _bitBucket |= (byte)(b & 0xFF);
                _bitsRead += 8;
            }

            var temp = (int)((_bitBucket >> (_bitsRead - bitCount)) & ((1UL << bitCount) - 1));
            _bitsRead -= bitCount;
            return temp;
        }

#if DEBUG
        public override string ToString()
        {
            // version
            var sb = new StringBuilder("MPEG");
            switch (Version)
            {
                case MpegVersion.Version1: sb.Append("1"); break;
                case MpegVersion.Version2: sb.Append("2"); break;
                case MpegVersion.Version25: sb.Append("2.5"); break;
            }

            // layer
            sb.Append(" Layer ");
            switch (Layer)
            {
                case MpegLayer.LayerI: sb.Append("I"); break;
                case MpegLayer.LayerII: sb.Append("II"); break;
                case MpegLayer.LayerIII: sb.Append("III"); break;
            }

            // bitrate
            sb.AppendFormat(" {0} kbps ", BitRate / 1000);

            // channel mode
            switch (ChannelMode)
            {
                case MpegChannelMode.Stereo:
                    sb.Append("Stereo");
                    break;
                case MpegChannelMode.JointStereo:
                    sb.Append("Joint Stereo");
                    switch (ChannelModeExtension)
                    {
                        case 1: sb.Append(" (I)"); break;
                        case 2: sb.Append(" (M/S)"); break;
                        case 3: sb.Append(" (M/S,I)"); break;
                    }
                    break;
                case MpegChannelMode.DualChannel:
                    sb.Append("Dual Channel");
                    break;
                case MpegChannelMode.Mono:
                    sb.Append("Mono");
                    break;
            }

            // sample rate
            sb.AppendFormat(" {0} KHz", (float)SampleRate / 1000);

            var flagList = new List<string>();
            // protection
            if (HasCrc) flagList.Add("CRC");

            // copyright
            if (IsCopyrighted) flagList.Add("Copyright");

            // original
            if (IsOriginal) flagList.Add("Original");

            // emphasis
            switch (EmphasisMode)
            {
                case 1:
                    flagList.Add("50/15 ms");
                    break;
                case 2:
                    flagList.Add("Invalid Emphasis");
                    break;
                case 3:
                    flagList.Add("CCIT J.17");
                    break;
            }

            if (flagList.Count > 0)
            {
                sb.AppendFormat(" ({0})", string.Join(",", flagList.ToArray()));
            }

            return sb.ToString();
        }
#endif
    }
}

// ---- Decoder/MpegStreamReader.cs ----
namespace NLayer.Decoder
{
    class MpegStreamReader
    {
        ID3Frame _id3Frame, _id3v1Frame;
        RiffHeaderFrame _riffHeaderFrame;

        VBRInfo _vbrInfo;
        MpegFrame _first, _current, _last, _lastFree;

        long _readOffset, _eofOffset;
        Stream _source;
        bool _canSeek, _endFound, _mixedFrameSize;
        object _readLock = new object();
        object _frameLock = new object();

        internal MpegStreamReader(Stream source)
        {
            _source = source;
            _canSeek = source.CanSeek;
            _readOffset = 0L;
            _eofOffset = long.MaxValue;

            // find the first Mpeg frame
            var frame = FindNextFrame();

            // Parse the ID3 tag now while the ReadBuffer is still near the start of the file.
            // iTunSMPB gapless data must be read eagerly; backward seeks via ReadBuffer are unreliable.
            if (_id3Frame != null) _id3Frame.ParseEagerIfNeeded();

            while (frame != null && !(frame is MpegFrame))
            {
                frame = FindNextFrame();
            }

            // if we still don't have a frame, we never sync'ed
            if (frame == null) throw new InvalidDataException("Not a valid MPEG file!");

            // the very next frame "should be" an mpeg frame
            frame = FindNextFrame();

            // if not, it's not a valid file
            if (frame == null || !(frame is MpegFrame)) throw new InvalidDataException("Not a valid MPEG file!");

            // seek to the first frame
            _current = _first;
        }

        FrameBase FindNextFrame()
        {
            // if we've found the end, don't bother looking for anything else
            if (_endFound) return null;

            var freeFrame = _lastFree;
            var lastFrameStart = _readOffset;

            lock (_frameLock)
            {
                // read 3 bytes
                var syncBuf = new byte[4];
                try
                {
                    if (Read(_readOffset, syncBuf, 0, 4) == 4)
                    {
                        // now loop until a frame is found
                        do
                        {
                            var sync = (uint)(syncBuf[0] << 24 | syncBuf[1] << 16 | syncBuf[2] << 8 | syncBuf[3]);

                            lastFrameStart = _readOffset;

                            // try ID3 first (for v2 frames)
                            if (_id3Frame == null)
                            {
                                var f = ID3Frame.TrySync(sync);
                                if (f != null)
                                {
                                    if (f.Validate(_readOffset, this))
                                    {
                                        if (!_canSeek) f.SaveBuffer();

                                        _readOffset += f.Length;
                                        DiscardThrough(_readOffset, true);

                                        return _id3Frame = f;
                                    }
                                }
                            }

                            // now look for a RIFF header
                            if (_first == null && _riffHeaderFrame == null)
                            {
                                var f = RiffHeaderFrame.TrySync(sync);
                                if (f != null)
                                {
                                    if (f.Validate(_readOffset, this))
                                    {
                                        _readOffset += f.Length;
                                        DiscardThrough(_readOffset, true);

                                        return _riffHeaderFrame = f;
                                    }
                                }
                            }

                            // finally, just try for an MPEG frame
                            var frame = MpegFrame.TrySync(sync);
                            if (frame != null)
                            {
                                if (frame.Validate(_readOffset, this)
                                   && !(freeFrame != null
                                       && (frame.Layer != freeFrame.Layer
                                          || frame.Version != freeFrame.Version
                                          || frame.SampleRate != freeFrame.SampleRate
                                          || frame.BitRateIndex > 0
                                          )
                                       )
                                   )
                                {
                                    if (!_canSeek)
                                    {
                                        frame.SaveBuffer();
                                        DiscardThrough(_readOffset + frame.FrameLength, true);
                                    }

                                    _readOffset += frame.FrameLength;

                                    if (_first == null)
                                    {
                                        if (_vbrInfo == null && (_vbrInfo = frame.ParseVBR()) != null)
                                        {
                                            return FindNextFrame();
                                        }
                                        else
                                        {
                                            frame.Number = 0;
                                            _first = _last = frame;
                                        }
                                    }
                                    else
                                    {
                                        if (frame.SampleCount != _first.SampleCount)
                                        {
                                            _mixedFrameSize = true;
                                        }

                                        frame.SampleOffset = _last.SampleCount + _last.SampleOffset;
                                        frame.Number = _last.Number + 1;
                                        _last = (_last.Next = frame);
                                    }

                                    if (frame.BitRateIndex == 0)
                                    {
                                        _lastFree = frame;
                                    }

                                    return frame;
                                }
                            }

                            // if we've read MPEG frames and can't figure out what frame type we have, try looking for a new ID3 tag
                            if (_last != null)
                            {
                                var f = ID3Frame.TrySync(sync);
                                if (f != null)
                                {
                                    if (f.Validate(_readOffset, this))
                                    {
                                        if (!_canSeek) f.SaveBuffer();

                                        // if it's a v1 tag, go ahead and parse it
                                        if (f.Version == 1)
                                        {
                                            _id3v1Frame = f;
                                        }
                                        else
                                        {
                                            // grrr...  the ID3 2.4 spec says tags can be anywhere in the file and that later tags can override earlier ones...  boo
                                            _id3Frame.Merge(f);
                                        }

                                        _readOffset += f.Length;
                                        DiscardThrough(_readOffset, true);

                                        return f;
                                    }
                                }
                            }

                            // well, we didn't find anything, so rinse and repeat with the next byte
                            ++_readOffset;
                            if (_first == null || !_canSeek) DiscardThrough(_readOffset, true);
                            Buffer.BlockCopy(syncBuf, 1, syncBuf, 0, 3);
                        } while (Read(_readOffset + 3, syncBuf, 3, 1) == 1);
                    }

                    // move the "end of frame" marker for the last free format frame (in case we have one)
                    // this is because we don't include the last four bytes otherwise
                    lastFrameStart += 4;

                    _endFound = true;
                    return null;
                }
                finally
                {
                    if (freeFrame != null)
                    {
                        freeFrame.Length = (int)(lastFrameStart - freeFrame.Offset);

                        if (!_canSeek)
                        {
                            // gotta finish filling the buffer!!
                            throw new InvalidOperationException("Free frames cannot be read properly from forward-only streams!");
                        }

                        // if _lastFree hasn't changed (we got a non-MPEG frame), clear it out
                        if (_lastFree == freeFrame)
                        {
                            _lastFree = null;
                        }
                    }
                }
            }
        }

        class ReadBuffer
        {
            public byte[] Data;
            public long BaseOffset;
            public int End;
            public int DiscardCount;

            object _localLock = new object();

            public ReadBuffer(int initialSize)
            {
                initialSize = 2 << (int)Math.Log(initialSize, 2);

                Data = new byte[initialSize];
            }

            public int Read(MpegStreamReader reader, long offset, byte[] buffer, int index, int count)
            {
                lock (_localLock)
                {
                    var startIdx = EnsureFilled(reader, offset, ref count);
                    
                    Buffer.BlockCopy(Data, startIdx, buffer, index, count);
                }
                return count;
            }

            public int ReadByte(MpegStreamReader reader, long offset)
            {
                lock (_localLock)
                {
                    var count = 1;
                    var startIdx = EnsureFilled(reader, offset, ref count);
                    if (count == 1)
                    {
                        return Data[startIdx];
                    }
                }
                return -1;
            }

            int EnsureFilled(MpegStreamReader reader, long offset, ref int count)
            {
                // if the offset & count are inside our buffer's range, just return the appropriate index
                var startIdx = (int)(offset - BaseOffset);
                int endIdx = startIdx + count;
                if (startIdx < 0 || endIdx > End)
                {
                    int readStart = 0, readCount = 0, moveCount = 0;
                    long readOffset = 0;

                    #region Decision-Making

                    if (startIdx < 0)
                    {
                        // if we can't seek, there's nothing we can do
                        if (!reader._source.CanSeek) throw new InvalidOperationException("Cannot seek backwards on a forward-only stream!");

                        // Seeking backwards before the start of the buffer.  The historic
                        // "keep the overlap" optimization tried an in-place backwards move of the
                        // buffered data, but both the move itself (a loop whose condition could
                        // never be true) and the surrounding bookkeeping (the subsequent read was
                        // written over the moved data instead of into the gap at the front) were
                        // broken, corrupting the buffer on backwards seeks and throwing/garbling
                        // audio (issues #7 and #38).  Just truncate and re-read from the requested
                        // offset, which is the same well-tested path already used when the request
                        // ends before the start of the buffer.
                        Truncate();

                        BaseOffset = offset;
                        readOffset = offset;
                        startIdx = 0;
                        endIdx = count;
                        readCount = count;
                    }
                    else // i.e., startIdx >= 0
                    {
                        // we only get to here if at least one byte of the request is past the end of the read data
                        // start with the simplest scenario and work our way up

                        // 1) We just need to fill the buffer a bit more
                        if (endIdx < Data.Length)
                        {
                            readCount = endIdx - End;
                            readStart = End;
                            readOffset = BaseOffset + readStart;
                        }
                        // 2) We need to discard some bytes, then fill the buffer
                        else if (endIdx - DiscardCount < Data.Length)
                        {
                            moveCount = DiscardCount;
                            readStart = End;
                            readCount = endIdx - readStart;
                            readOffset = BaseOffset + readStart;
                        }
                        // 3) We need to expand the buffer to hold all the existing & requested data
                        else if (Data.Length * 2 <= 16384)
                        {
                            // by definition, we discard
                            moveCount = DiscardCount;
                            readStart = End;
                            readCount = endIdx - End;
                            readOffset = BaseOffset + readStart;
                        }
                        // 4) We have to throw away some data that hasn't been discarded
                        else
                        {
                            // just truncate
                            Truncate();

                            // set up our read parameters
                            BaseOffset = offset;
                            readOffset = offset;
                            startIdx = 0;
                            endIdx = count;

                            // how much do we have to read?
                            readCount = count;
                        }
                    }

                    #endregion

                    #region Buffer Resizing & Data Moving

                    if (endIdx - moveCount > Data.Length || readStart + readCount - moveCount > Data.Length)
                    {
                        var newSize = Data.Length * 2;
                        while (newSize < endIdx - moveCount)
                        {
                            newSize *= 2;
                        }

                        var newBuf = new byte[newSize];

                        // forward or neutral copy (moveCount is always >= 0; it only ever
                        // carries the discard count now that backwards seeks truncate)
                        Buffer.BlockCopy(Data, moveCount, newBuf, 0, End - moveCount);

                        DiscardCount -= moveCount;
                        Data = newBuf;
                    }
                    else if (moveCount > 0)
                    {
                        // forward move
                        Buffer.BlockCopy(Data, moveCount, Data, 0, End - moveCount);

                        DiscardCount -= moveCount;
                    }

                    BaseOffset += moveCount;
                    readStart -= moveCount;
                    startIdx -= moveCount;
                    endIdx -= moveCount;
                    End -= moveCount;

                    #endregion

                    #region Buffer Filling

                    lock (reader._readLock)
                    {
                        if (readCount > 0 && reader._source.Position != readOffset && readOffset < reader._eofOffset)
                        {
                            if (reader._canSeek)
                            {
                                try
                                {
                                    reader._source.Position = readOffset;
                                }
                                catch (EndOfStreamException)
                                {
                                    reader._eofOffset = reader._source.Length;
                                    readCount = 0;
                                }
                            }
                            else
                            {
                                // ugh, gotta read bytes until we've reached the desired offset
                                var seekCount = readOffset - reader._source.Position;
                                while (--seekCount >= 0)
                                {
                                    if (reader._source.ReadByte() == -1)
                                    {
                                        reader._eofOffset = reader._source.Position;
                                        readCount = 0;
                                        break;
                                    }
                                }
                            }
                        }

                        while (readCount > 0 && readOffset < reader._eofOffset)
                        {
                            var temp = reader._source.Read(Data, readStart, readCount);
                            if (temp == 0)
                            {
                                break;
                            }
                            readStart += temp;
                            readOffset += temp;
                            readCount -= temp;
                        }

                        if (readStart > End)
                        {
                            End = readStart;
                        }

                        if (End < endIdx)
                        {
                            // we didn't get a full read...
                            count = Math.Max(0, End - startIdx);
                        }
                        // NB: if desired, switch to "minimal reads" by commenting-out this clause
                        else if (End < Data.Length)
                        {
                            // try to finish filling the buffer
                            var temp = reader._source.Read(Data, End, Data.Length - End);
                            End += temp;
                        }
                    }

                    #endregion
                }

                return startIdx;
            }

            public void DiscardThrough(long offset)
            {
                lock (_localLock)
                {
                    var count = (int)(offset - BaseOffset);
                    DiscardCount = Math.Max(count, DiscardCount);

                    if (DiscardCount >= Data.Length) CommitDiscard();
                }
            }

            void Truncate()
            {
                End = 0;
                DiscardCount = 0;
            }

            void CommitDiscard()
            {
                if (DiscardCount >= Data.Length || DiscardCount >= End)
                {
                    // we have been told to discard the entire buffer
                    BaseOffset += DiscardCount;
                    End = 0;
                }
                else
                {
                    // just discard the first part...
                    //Array.Copy(_readBuf, _readBufDiscardCount, _readBuf, 0, _readBufEnd - _readBufDiscardCount);
                    Buffer.BlockCopy(Data, DiscardCount, Data, 0, End - DiscardCount);
                    BaseOffset += DiscardCount;
                    End -= DiscardCount;
                }
                DiscardCount = 0;
            }
        }

        ReadBuffer _readBuf = new ReadBuffer(2048);

        internal int Read(long offset, byte[] buffer, int index, int count)
        {
            // make sure the offset is at least positive
            if (offset < 0L) throw new ArgumentOutOfRangeException("offset");

            // make sure the buffer is valid
            if (index < 0 || index + count > buffer.Length) throw new ArgumentOutOfRangeException("index");

            return _readBuf.Read(this, offset, buffer, index, count);
        }

        internal int ReadByte(long offset)
        {
            if (offset < 0L) throw new ArgumentOutOfRangeException("offset");

            return _readBuf.ReadByte(this, offset);
        }

        internal void DiscardThrough(long offset, bool minimalRead)
        {
            _readBuf.DiscardThrough(offset);
        }


        internal void ReadToEnd()
        {
            try
            {
                var maxAllocation = 40000;
                if (_id3Frame != null)
                {
                    maxAllocation += _id3Frame.Length;
                }

                while (!_endFound)
                {
                    FindNextFrame();

                    while (!_canSeek && FrameBase.TotalAllocation >= maxAllocation)
                    {
#if NET35 
                        System.Threading.Thread.Sleep(500);
#else
                        System.Threading.Tasks.Task.Delay(500).Wait(); //
#endif
                    }
                }
            }
            catch (ObjectDisposedException)
            {
                // in case the stream was disposed before we finished...
            }
        }


        internal bool CanSeek
        {
            get { return _canSeek; }
        }

        internal long SampleCount
        {
            get
            {
                if (_vbrInfo != null) return _vbrInfo.VBRStreamSampleCount;

                if (!_canSeek) return -1;

                ReadToEnd();
                return _last.SampleCount + _last.SampleOffset;
            }
        }

        internal int EncoderDelay
        {
            get
            {
                if (_vbrInfo != null && _vbrInfo.EncoderDelay > 0) return _vbrInfo.EncoderDelay;
                if (_id3Frame != null) return _id3Frame.EncoderDelay;
                return 0;
            }
        }

        internal int EncoderPadding
        {
            get
            {
                if (_vbrInfo != null && _vbrInfo.EncoderPadding > 0) return _vbrInfo.EncoderPadding;
                if (_id3Frame != null) return _id3Frame.EncoderPadding;
                return 0;
            }
        }

        internal int SampleRate
        {
            get
            {
                if (_vbrInfo != null) return _vbrInfo.SampleRate;
                return _first.SampleRate;
            }
        }

        internal int Channels
        {
            get
            {
                if (_vbrInfo != null) return _vbrInfo.Channels;
                return _first.Channels;
            }
        }

        internal int FirstFrameSampleCount
        {
            get { return (_first != null ? _first.SampleCount : 0); }
        }


        internal long SeekTo(long sampleNumber)
        {
            if (!_canSeek) throw new InvalidOperationException("Cannot seek!");

            // first try to "seek" by calculating the frame number
            var cnt = (int)(sampleNumber / _first.SampleCount);
            var frame = _first;
            if (_current != null && _current.Number <= cnt && _current.SampleOffset <= sampleNumber)
            {
                // if this fires, we can short-circuit things a bit...
                frame = _current;
                cnt -= frame.Number;
            }
            while (!_mixedFrameSize && --cnt >= 0 && frame != null)
            {
                // make sure we have more frames to look at
                if (frame == _last && !_endFound)
                {
                    do
                    {
                        FindNextFrame();
                    } while (frame == _last && !_endFound);
                }

                // if we've found a different frame size, fall through...
                if (_mixedFrameSize)
                {
                    break;
                }

                frame = frame.Next;
            }

            // this should not run unless we found mixed frames...
            while (frame != null && frame.SampleOffset + frame.SampleCount < sampleNumber)
            {
                if (frame == _last && !_endFound)
                {
                    do
                    {
                        FindNextFrame();
                    } while (frame == _last && !_endFound);
                }

                frame = frame.Next;
            }
            if (frame == null) return -1;
            return (_current = frame).SampleOffset;
        }

        internal MpegFrame NextFrame()
        {
            // if _current is null, we've returned the last frame already
            var frame = _current;
            if (frame != null)
            {
                if (_canSeek)
                {
                    frame.SaveBuffer();
                    DiscardThrough(frame.Offset + frame.FrameLength, false);
                }

                if (frame == _last && !_endFound)
                {
                    do
                    {
                        FindNextFrame();
                    } while (frame == _last && !_endFound);
                }

                _current = frame.Next;

                if (!_canSeek)
                {
                    // if we're in a forward-only stream, don't bother keeping the frames that have already been processed
                    lock (_frameLock)
                    {
                        var temp = _first;
                        _first = temp.Next;
                        temp.Next = null;
                    }
                }
            }
            return frame;
        }

        internal MpegFrame GetCurrentFrame()
        {
            return _current;
        }
    }
}

// ---- Decoder/RiffHeaderFrame.cs ----
namespace NLayer.Decoder
{
    /// <summary>
    /// RIFF header reader
    /// </summary>
    class RiffHeaderFrame : FrameBase
    {
        internal static RiffHeaderFrame TrySync(uint syncMark)
        {
            if (syncMark == 0x52494646U)
            {
                return new RiffHeaderFrame();
            }

            return null;
        }

        RiffHeaderFrame()
        {

        }

        protected override int Validate()
        {
            var buf = new byte[4];

            // we expect this to be the "WAVE" chunk
            if (Read(8, buf) != 4) return -1;
            if (buf[0] != 'W' || buf[1] != 'A' || buf[2] != 'V' || buf[3] != 'E') return -1;

            // now the "fmt " chunk
            if (Read(12, buf) != 4) return -1;
            if (buf[0] != 'f' || buf[1] != 'm' || buf[2] != 't' || buf[3] != ' ') return -1;

            // we've found the fmt chunk, so look for the data chunk
            var offset = 16;
            while (true)
            {
                // read the length and seek forward
                if (Read(offset, buf) != 4) return -1;
                offset += 4 + BitConverter.ToInt32(buf, 0);

                // get the chunk ID
                if (Read(offset, buf) != 4) return -1;
                offset += 4;

                // if it's not the data chunk, try again
                if (buf[0] == 'd' && buf[1] == 'a' && buf[2] == 't' && buf[3] == 'a') break;
            }

            // ... and now we know exactly where the frame ends
            return offset + 4;
        }
    }
}

// ---- Decoder/VBRInfo.cs ----
namespace NLayer.Decoder
{
    class VBRInfo
    {
        internal VBRInfo() { }

        internal int SampleCount { get; set; }
        internal int SampleRate { get; set; }
        internal int Channels { get; set; }
        internal int VBRFrames { get; set; }
        internal int VBRBytes { get; set; }
        internal int VBRQuality { get; set; }
        internal int VBRDelay { get; set; }
        internal int EncoderDelay { get; set; }
        internal int EncoderPadding { get; set; }

        internal long VBRStreamSampleCount
        {
            get
            {
                // we assume the entire stream is consistent wrt samples per frame
                return VBRFrames * SampleCount;
            }
        }

        internal int VBRAverageBitrate
        {
            get
            {
                return (int)((VBRBytes / (VBRStreamSampleCount / (double)SampleRate)) * 8);
            }
        }
    }
}
