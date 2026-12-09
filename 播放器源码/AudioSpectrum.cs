using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;

namespace LocalMusic
{
    internal sealed class PlaybackSpectrum
    {
        private const int BlockSeconds = 8;
        private readonly Dictionary<int, SpectrumBlock> _blocks = new Dictionary<int, SpectrumBlock>();
        private CancellationTokenSource _cancellation = new CancellationTokenSource();
        private Task<SpectrumBlock> _reading;
        private string _path;
        private int _readingIndex;

        public float[] Get(string path, double position, double duration)
        {
            if (!StringComparer.OrdinalIgnoreCase.Equals(_path, path))
            {
                Reset();
                _path = path;
            }
            int index = (int)(position / BlockSeconds);
            if (_reading != null && _reading.IsCompleted)
            {
                if (_reading.Status == TaskStatus.RanToCompletion)
                    _blocks[_readingIndex] = _reading.Result;
                _reading = null;
            }
            foreach (int stale in _blocks.Keys.Where(i => Math.Abs(i - index) > 1).ToArray())
                _blocks.Remove(stale);

            SpectrumBlock block;
            bool loaded = _blocks.TryGetValue(index, out block);
            bool available = loaded && block.Frames.Count > 0;
            double boundary = (index + 1) * BlockSeconds;
            if (_reading == null)
            {
                if (!loaded)
                    Read(path, index);
                else if (available && boundary - position < 1.6 && (duration <= 0 || boundary < duration) && !_blocks.ContainsKey(index + 1))
                    Read(path, index + 1);
            }
            if (available)
                return block.At(position);
            SpectrumBlock adjacent;
            return _blocks.TryGetValue(index - 1, out adjacent) ? adjacent.At(position) : null;
        }

        private void Read(string path, int index)
        {
            _readingIndex = index;
            CancellationToken token = _cancellation.Token;
            double begin = Math.Max(0, index * BlockSeconds - .35);
            double end = (index + 1) * BlockSeconds + .35;
            _reading = Task.Run(() =>
            {
                try { return PcmSpectrum.Read(path, begin, end, token); }
                catch (COMException) { return new SpectrumBlock(); }
                catch (InvalidDataException) { return new SpectrumBlock(); }
                catch (DllNotFoundException) { return new SpectrumBlock(); }
                catch (EntryPointNotFoundException) { return new SpectrumBlock(); }
            }, token);
        }

        public void Reset()
        {
            _cancellation.Cancel();
            _cancellation.Dispose();
            _cancellation = new CancellationTokenSource();
            _reading = null;
            _blocks.Clear();
            _path = null;
        }
    }

    internal sealed class SpectrumBlock
    {
        public readonly List<SpectrumFrame> Frames = new List<SpectrumFrame>();

        public float[] At(double seconds)
        {
            if (Frames.Count == 0 || seconds < Frames[0].Time - .18 || seconds > Frames[Frames.Count - 1].Time + .18)
                return null;
            int left = 0;
            int right = Frames.Count;
            while (left < right)
            {
                int middle = (left + right) / 2;
                if (Frames[middle].Time <= seconds)
                    left = middle + 1;
                else
                    right = middle;
            }
            return Frames[Math.Max(0, left - 1)].Bands;
        }
    }

    internal sealed class SpectrumFrame
    {
        public readonly double Time;
        public readonly float[] Bands;

        public SpectrumFrame(double time, float[] bands)
        {
            Time = time;
            Bands = bands;
        }
    }

    internal sealed class SpectrumTransform
    {
        public const int Bands = 36;
        private const int Size = 2048;
        private readonly double[] _sampleBuffer = new double[Size];
        private readonly double[] _real = new double[Size];
        private readonly double[] _imaginary = new double[Size];
        private readonly double[] _window = new double[Size];
        private readonly double[] _cos = new double[Size / 2];
        private readonly double[] _sin = new double[Size / 2];
        private readonly int[] _reversed = new int[Size];
        private readonly int[] _bandMin = new int[Bands];
        private readonly int[] _bandMax = new int[Bands];
        private readonly int _rate;
        private readonly int _step;
        private int _cursor;
        private int _untilFrame = Size;

        public SpectrumTransform(int rate)
        {
            _rate = rate;
            _step = Math.Max(1, rate / 30);
            for (int i = 0; i < Size; i++)
            {
                _window[i] = .5 - .5 * Math.Cos(2 * Math.PI * i / (Size - 1));
                if (i < Size / 2)
                {
                    _cos[i] = Math.Cos(-2 * Math.PI * i / Size);
                    _sin[i] = Math.Sin(-2 * Math.PI * i / Size);
                }
                int reversed = 0;
                for (int bits = i, place = Size; place > 1; place >>= 1, bits >>= 1)
                    reversed = (reversed << 1) | (bits & 1);
                _reversed[i] = reversed;
            }
            double spread = Math.Min(15000, rate * .47) / 36;
            for (int i = 0; i < Bands; i++)
            {
                _bandMin[i] = Math.Max(1, (int)(36 * Math.Pow(spread, (double)i / Bands) * Size / rate));
                _bandMax[i] = Math.Min(Size / 2, Math.Max(_bandMin[i] + 1,
                    (int)Math.Ceiling(36 * Math.Pow(spread, (double)(i + 1) / Bands) * Size / rate)));
            }
        }

        public void Push(double value, double time, SpectrumBlock output)
        {
            _sampleBuffer[_cursor] = value;
            _cursor = (_cursor + 1) & (Size - 1);
            if (--_untilFrame != 0)
                return;
            _untilFrame = _step;
            output.Frames.Add(new SpectrumFrame(Math.Max(0, time - Size * .5 / _rate), Transform()));
        }

        private float[] Transform()
        {
            for (int i = 0; i < Size; i++)
            {
                int index = _reversed[i];
                _real[index] = _sampleBuffer[(_cursor + i) & (Size - 1)] * _window[i];
                _imaginary[index] = 0;
            }
            for (int width = 2; width <= Size; width <<= 1)
            {
                int half = width / 2;
                int step = Size / width;
                for (int start = 0; start < Size; start += width)
                {
                    for (int i = 0, twiddle = 0; i < half; i++, twiddle += step)
                    {
                        int first = start + i;
                        int second = first + half;
                        double re = _real[second] * _cos[twiddle] - _imaginary[second] * _sin[twiddle];
                        double im = _real[second] * _sin[twiddle] + _imaginary[second] * _cos[twiddle];
                        _real[second] = _real[first] - re;
                        _imaginary[second] = _imaginary[first] - im;
                        _real[first] += re;
                        _imaginary[first] += im;
                    }
                }
            }
            var bands = new float[Bands];
            double normalization = 16d / (Size * Size);
            for (int i = 0; i < Bands; i++)
            {
                double power = 0;
                for (int bin = _bandMin[i]; bin < _bandMax[i]; bin++)
                    power = Math.Max(power, _real[bin] * _real[bin] + _imaginary[bin] * _imaginary[bin]);
                double level = 10 * Math.Log10(Math.Max(1e-10, power * normalization));
                bands[i] = (float)Math.Max(0, Math.Min(1, (level + 55 + i * .25) / 53));
            }
            return bands;
        }
    }

    internal static class PcmSpectrum
    {
        private const int FirstAudioStream = unchecked((int)0xfffffffd);
        private const int AllStreams = unchecked((int)0xfffffffe);
        private const int EndOfStream = 0x02;
        private static readonly Guid MajorKey = new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
        private static readonly Guid SubtypeKey = new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        private static readonly Guid Audio = new Guid("73647561-0000-0010-8000-00aa00389b71");
        private static readonly Guid Pcm = new Guid("00000001-0000-0010-8000-00aa00389b71");
        private static readonly Guid SampleRate = new Guid("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
        private static readonly Guid Channels = new Guid("37e48bf5-645e-4c5b-89de-ada9e29b696a");
        private static readonly Guid Bits = new Guid("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");

        public static SpectrumBlock Read(string path, double begin, double end, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Check(MFStartup(0x00020070, 1));
            SourceReader reader = null;
            MediaType request = null;
            MediaType format = null;
            try
            {
                Check(MFCreateSourceReaderFromURL(path, IntPtr.Zero, out reader));
                Check(reader.SetStreamSelection(AllStreams, false));
                Check(reader.SetStreamSelection(FirstAudioStream, true));
                Check(MFCreateMediaType(out request));
                var major = MajorKey;
                var subtype = SubtypeKey;
                var audio = Audio;
                var pcm = Pcm;
                Check(request.SetGuid(ref major, ref audio));
                Check(request.SetGuid(ref subtype, ref pcm));
                Check(reader.SetCurrentMediaType(FirstAudioStream, IntPtr.Zero, request));
                Check(reader.GetCurrentMediaType(FirstAudioStream, out format));
                int rate = ReadAttribute(format, SampleRate);
                int channels = ReadAttribute(format, Channels);
                int bits = ReadAttribute(format, Bits);
                if (rate < 8000 || rate > 384000 || channels < 1 || channels > 32 || (bits != 16 && bits != 24 && bits != 32))
                    throw new InvalidDataException("Unsupported PCM format.");
                if (begin > 0)
                {
                    var timeFormat = Guid.Empty;
                    var position = new VariantLong { Type = 20, Value = (long)(begin * TimeSpan.TicksPerSecond) };
                    Check(reader.SetCurrentPosition(ref timeFormat, ref position));
                }
                return ReadSamples(reader, begin, end, rate, channels, bits / 8, token);
            }
            finally
            {
                Release(format);
                Release(request);
                Release(reader);
                MFShutdown();
            }
        }

        private static SpectrumBlock ReadSamples(SourceReader reader, double begin, double end,
            int rate, int channels, int sampleBytes, CancellationToken token)
        {
            var transform = new SpectrumTransform(rate);
            var block = new SpectrumBlock();
            var bytes = new byte[0];
            int frameBytes = channels * sampleBytes;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int stream, flags;
                long timestamp;
                Sample sample;
                Check(reader.ReadSample(FirstAudioStream, 0, out stream, out flags, out timestamp, out sample));
                double start = timestamp / (double)TimeSpan.TicksPerSecond;
                try
                {
                    if ((flags & 1) != 0)
                        throw new InvalidDataException("The decoder stopped reading the audio stream.");
                    if (start >= end || (flags & EndOfStream) != 0)
                        break;
                    if (sample == null)
                        continue;
                    if (start < begin - .2)
                        continue;
                    MediaBuffer buffer = null;
                    try
                    {
                        Check(sample.ConvertToContiguousBuffer(out buffer));
                        IntPtr data;
                        int maximum, length;
                        Check(buffer.Lock(out data, out maximum, out length));
                        try
                        {
                            if (bytes.Length < length)
                                bytes = new byte[length];
                            Marshal.Copy(data, bytes, 0, length);
                        }
                        finally { buffer.Unlock(); }
                        for (int offset = 0; offset <= length - frameBytes; offset += frameBytes)
                        {
                            double value = 0;
                            for (int c = 0; c < channels; c++)
                                value += ReadSampleValue(bytes, offset + c * sampleBytes, sampleBytes);
                            transform.Push(value / channels, start + (offset / frameBytes) / (double)rate, block);
                        }
                    }
                    finally { Release(buffer); }
                }
                finally { Release(sample); }
            }
            return block;
        }

        private static double ReadSampleValue(byte[] data, int offset, int width)
        {
            int sample = 0;
            for (int i = 0; i < width; i++)
                sample |= data[offset + i] << (8 * i);
            int shift = 32 - width * 8;
            return (sample << shift) / 2147483648d;
        }

        private static int ReadAttribute(MediaType type, Guid key)
        {
            int value;
            Check(type.GetUInt32(ref key, out value));
            return value;
        }

        private static void Check(int result) { if (result < 0) Marshal.ThrowExceptionForHR(result); }
        private static void Release(object value) { if (value != null) Marshal.ReleaseComObject(value); }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct VariantLong
        {
            [FieldOffset(0)] public ushort Type;
            [FieldOffset(8)] public long Value;
        }

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFStartup(int version, int flags);
        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFShutdown();
        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFCreateMediaType(out MediaType mediaType);
        [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int MFCreateSourceReaderFromURL(string url, IntPtr attributes, out SourceReader reader);

        [ComImport, Guid("70AE66F2-C809-4E4F-8915-BDCB406B7993"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface SourceReader
        {
            void _VtblGap1_1();
            [PreserveSig] int SetStreamSelection(int index, [MarshalAs(UnmanagedType.Bool)] bool selected);
            void _VtblGap2_1();
            [PreserveSig] int GetCurrentMediaType(int index, out MediaType mediaType);
            [PreserveSig] int SetCurrentMediaType(int index, IntPtr reserved, MediaType mediaType);
            [PreserveSig] int SetCurrentPosition(ref Guid timeFormat, ref VariantLong position);
            [PreserveSig] int ReadSample(int index, int control, out int actualIndex, out int flags, out long stamp, out Sample sample);
        }

        // IMFMediaType inherits IMFAttributes. The gaps are its unused attribute methods.
        [ComImport, Guid("44AE0FA8-EA31-4109-8D2E-4CAE4997C555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface MediaType
        {
            void _VtblGap1_4();
            [PreserveSig] int GetUInt32(ref Guid key, out int value);
            void _VtblGap2_16();
            [PreserveSig] int SetGuid(ref Guid key, ref Guid value);
        }

        [ComImport, Guid("C40A00F2-B93A-4D80-AE8C-5A1C634F58E4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface Sample
        {
            // IMFAttributes followed by eight IMFSample methods precede this method.
            void _VtblGap1_38();
            [PreserveSig] int ConvertToContiguousBuffer(out MediaBuffer buffer);
        }

        [ComImport, Guid("045FA593-8799-42B8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface MediaBuffer
        {
            [PreserveSig] int Lock(out IntPtr data, out int maxLength, out int currentLength);
            [PreserveSig] int Unlock();
        }
    }

    internal sealed class VinylVisualizer : FrameworkElement
    {
        private const int BarCount = SpectrumTransform.Bands * 2;
        private readonly double[] _levels = new double[SpectrumTransform.Bands];
        private readonly Pen[] _bars = new Pen[BarCount];
        private readonly Pen[] _ticks = new Pen[BarCount];
        private static readonly Point Origin = new Point(0, 0);
        private static readonly Pen LabelMark = MakePen(Color.FromArgb(192, 255, 255, 255), 1.5);
        private static readonly Pen LabelRule = MakePen(Color.FromArgb(117, 255, 255, 255), .6);
        private static readonly Brush Spindle = MakeBrush(Color.FromRgb(23, 20, 22));
        private static readonly Brush Reflection = CreateReflection();
        private Pen _rim;
        private Pen _groove;
        private Brush _disc;
        private Brush _glow;
        private Brush _label;
        private double _angle;

        public VinylVisualizer()
        {
            IsHitTestVisible = false;
        }

        public void SetTheme(ResourceDictionary theme)
        {
            Color low = ReadColor(theme, "SpectrumLow");
            Color high = ReadColor(theme, "SpectrumHigh");
            Color groove = ReadColor(theme, "RecordGroove");
            _rim = MakePen(groove, 1);
            _groove = MakePen(Color.FromArgb(146, groove.R, groove.G, groove.B), .55);
            _label = MakeBrush(ReadColor(theme, "RecordLabel"));
            _disc = new RadialGradientBrush(ReadColor(theme, "RecordInner"), ReadColor(theme, "RecordEdge"));
            _glow = new RadialGradientBrush(Color.FromArgb(68, low.R, low.G, low.B), Color.FromArgb(0, low.R, low.G, low.B));
            _disc.Freeze();
            _glow.Freeze();
            for (int i = 0; i < BarCount; i++)
            {
                double blend = (1 - Math.Cos(2 * Math.PI * i / BarCount)) * .5;
                var color = Color.FromRgb(
                    (byte)(low.R + (high.R - low.R) * blend),
                    (byte)(low.G + (high.G - low.G) * blend),
                    (byte)(low.B + (high.B - low.B) * blend));
                _bars[i] = MakePen(color, 2.5);
                _ticks[i] = MakePen(Color.FromArgb(103, color.R, color.G, color.B), 1.7);
            }
            InvalidateVisual();
        }

        public void Update(float[] bands, double position)
        {
            double angle = (position * 120) % 360;
            bool changed = Math.Abs(angle - _angle) > .05;
            _angle = angle;
            for (int i = 0; i < _levels.Length; i++)
            {
                double target = bands == null ? 0 : bands[i];
                double current = _levels[i];
                double next = current + (target - current) * (target > current ? .72 : .42);
                _levels[i] = next < .009 ? 0 : next;
                changed |= Math.Abs(_levels[i] - current) > .001;
            }
            if (changed)
                InvalidateVisual();
        }

        public void Reset()
        {
            _angle = 0;
            Array.Clear(_levels, 0, _levels.Length);
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext drawing)
        {
            double span = Math.Min(ActualWidth, ActualHeight);
            if (span <= 0 || _disc == null)
                return;
            var center = new Point(ActualWidth * .5, ActualHeight * .5);
            double edge = span * .375;
            double radius = span * .332;
            drawing.DrawEllipse(_glow, null, center, span * .49, span * .49);
            for (int i = 0; i < BarCount; i++)
            {
                double angle = 2 * Math.PI * i / BarCount - Math.PI / 2;
                double x = Math.Cos(angle);
                double y = Math.Sin(angle);
                int band = i < _levels.Length ? i : BarCount - 1 - i;
                double level = _levels[band];
                double length = 2 + span * .101 * Math.Pow(level, 1.15);
                var start = new Point(center.X + x * edge, center.Y + y * edge);
                var end = new Point(center.X + x * (edge + length), center.Y + y * (edge + length));
                drawing.DrawLine(level > .038 ? _bars[i] : _ticks[i], start, end);
            }
            drawing.PushTransform(new TranslateTransform(center.X, center.Y));
            drawing.PushTransform(new RotateTransform(_angle));
            drawing.PushTransform(new ScaleTransform(radius / 100, radius / 100));
            drawing.DrawEllipse(_disc, _rim, Origin, 100, 100);
            drawing.DrawEllipse(Reflection, null, Origin, 99, 99);
            for (int groove = 39; groove < 97; groove += 4)
                drawing.DrawEllipse(null, _groove, Origin, groove, groove);
            drawing.DrawEllipse(_label, null, Origin, 32, 32);
            drawing.DrawEllipse(null, LabelRule, Origin, 27.5, 27.5);
            drawing.DrawLine(LabelMark, new Point(-10, -13), new Point(10, -13));
            drawing.DrawLine(LabelRule, new Point(-8, 13), new Point(8, 13));
            drawing.DrawLine(LabelRule, new Point(-5, 16), new Point(5, 16));
            drawing.DrawEllipse(Spindle, null, Origin, 2.5, 2.5);
            drawing.Pop();
            drawing.Pop();
            drawing.Pop();
        }

        private static Brush CreateReflection()
        {
            var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
            brush.GradientStops.Add(new GradientStop(Colors.Transparent, .05));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(37, 255, 242, 246), .28));
            brush.GradientStops.Add(new GradientStop(Colors.Transparent, .47));
            brush.GradientStops.Add(new GradientStop(Colors.Transparent, .60));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(24, 243, 248, 255), .72));
            brush.GradientStops.Add(new GradientStop(Colors.Transparent, .95));
            brush.Freeze();
            return brush;
        }

        private static Brush MakeBrush(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        private static Pen MakePen(Color color, double width)
        {
            var pen = new Pen(new SolidColorBrush(color), width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            pen.Freeze();
            return pen;
        }

        private static Color ReadColor(ResourceDictionary theme, string name)
        {
            return ((SolidColorBrush)theme[name]).Color;
        }
    }
}
