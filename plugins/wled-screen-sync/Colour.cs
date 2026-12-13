using System;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;

// Update is called only by Main. A stop request stays latched until the old
// owner has exited, even if the next frame requests picture capture again.
internal sealed class PictureWorker
{
    private readonly Action<Func<bool>> capture;
    private readonly Action release;
    private System.Threading.Thread owner;
    private volatile bool stopRequested;
    internal PictureWorker(Action<Func<bool>> capture, Action release)
    {
        this.capture = capture;
        this.release = release;
    }
    private readonly object sync = new object();
    private bool closing;
    internal void Shutdown()
    {
        System.Threading.Thread running;
        lock(sync)
        {
            closing=true;
            stopRequested=true;
            running=owner;
        }
        // Only the worker releases native buffers, after the last call returns.
        if(running!=null && running!=System.Threading.Thread.CurrentThread) running.Join();
    }
    internal void Update(bool wanted)
    {
        lock(sync) if(!closing) UpdateOwner(wanted);
    }
    private void UpdateOwner(bool wanted)
    {
        if (!wanted) stopRequested = true;
        if (owner != null)
        {
            if (!owner.Join(0)) return;
            owner = null;
        }
        if (!wanted) return;
        stopRequested = false;
        owner = new System.Threading.Thread(delegate() {
            try { capture(() => !stopRequested); }
            finally { release(); }
        }) { IsBackground = true };
        owner.Start();
    }
}

internal static class WledAmbiPpi
{
    [DllImport("libvconf.so.0", EntryPoint="vconf_get_int", CharSet=CharSet.Ansi)]
    private static extern int VconfGetInt(string key, out int value);
    [DllImport("libdl.so.2", EntryPoint = "dlopen", CharSet = CharSet.Ansi)]
    private static extern IntPtr dlopen(string filename, int flags);
    [DllImport("libdl.so.2", EntryPoint = "dlclose")]
    private static extern int dlclose(IntPtr handle);
    [DllImport("libdl.so.2", EntryPoint = "dlsym", CharSet = CharSet.Ansi)]
    private static extern IntPtr dlsym(IntPtr handle, string symbol);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int CondFn(IntPtr buf);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int PosFn(int slot, int x, int y);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int PixFn(int slot, IntPtr buf);
    private static PosFn _pos; private static PixFn _pix;
    private static int _slots, _blkW, _blkH, _sleepMs, _fullW, _fullH;
    private static IntPtr _colBuf;
    private static bool _ppiReady, _ppiDead;
    private static string _ppiInitError, _ppiFamily;

    internal static (string Family, IntPtr Condition, IntPtr Position, IntPtr Pixel, string Error)
        ResolveSampler(Func<string, IntPtr> lookup)
    {
        // Firmware generations use different prefixes. Never mix functions across families.
        var missing = new System.Collections.Generic.List<string>();
        foreach (string family in new[] { "ppi_ve", "ve", "cs_ve" })
        {
            string condition = family + "_get_rgb_measure_condition";
            string position = family + "_set_rgb_measure_position";
            string pixel = family + "_get_rgb_measure_pixel";
            IntPtr fc = lookup(condition), fp = lookup(position), fx = lookup(pixel);
            if (fc != IntPtr.Zero && fp != IntPtr.Zero && fx != IntPtr.Zero)
                return (family, fc, fp, fx, null);
            missing.Add(fc == IntPtr.Zero ? condition : fp == IntPtr.Zero ? position : pixel);
        }
        return (null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, "missing " + string.Join(" / ", missing));
    }

    internal static bool UseSampler(bool samplerOnly, bool recovering, bool planeAvailable, int failures)
    {
        // Any repeated failure, including rc=-2, qualifies for fallback.
        return samplerOnly || (!recovering && (!planeAvailable || failures >= 3));
    }

    private static bool PpiVeInitFailed(string reason, IntPtr library)
    {
        _ppiInitError = reason;
        if (library != IntPtr.Zero)
        {
            _ppiDead = true;
            dlclose(library);
        }
        Console.WriteLine("ppiVe: " + reason);
        return false;
    }

    private static bool PpiVeInit()
    {
        if (_ppiReady) return true;
        if (_ppiDead) return false;   // lib nao tem a API nessa firmware: tenta uma vez so
        IntPtr lib = dlopen("/usr/lib/libvideoenhance.so", 2);
        if (lib == IntPtr.Zero) lib = dlopen("libvideoenhance.so", 1);
        if (lib == IntPtr.Zero) return PpiVeInitFailed("could not load libvideoenhance.so", lib);
        var api = ResolveSampler(name => dlsym(lib, name));
        if (api.Error != null) return PpiVeInitFailed(api.Error, lib);
        _ppiFamily = api.Family;
        IntPtr cb = Marshal.AllocHGlobal(256);
        Marshal.Copy(new byte[256], 0, cb, 256);
        int rc = Marshal.GetDelegateForFunctionPointer<CondFn>(api.Condition)(cb);
        if (rc < 0)
        {
            Marshal.FreeHGlobal(cb);
            return PpiVeInitFailed(_ppiFamily + "_get_rgb_measure_condition returned rc=" + rc, lib);
        }
        _slots = Marshal.ReadInt32(cb, 0); _blkW = Marshal.ReadInt32(cb, 4);
        _blkH = Marshal.ReadInt32(cb, 8); _sleepMs = Marshal.ReadInt32(cb, 12);
        _fullW = Marshal.ReadInt32(cb, 16); _fullH = Marshal.ReadInt32(cb, 20);
        Marshal.FreeHGlobal(cb);
        if (_slots <= 0 || _fullW <= 0 || _fullH <= 0)
            return PpiVeInitFailed(_ppiFamily + " invalid sampler conditions (slots=" + _slots + " size=" + _fullW + "x" + _fullH + ")", lib);
        if (_slots > 16) _slots = 16;
        if (_sleepMs < 1) _sleepMs = 20;
        _sleepMs = Math.Min(_sleepMs, 100);
        _pos = Marshal.GetDelegateForFunctionPointer<PosFn>(api.Position);
        _pix = Marshal.GetDelegateForFunctionPointer<PixFn>(api.Pixel);
        _colBuf = Marshal.AllocHGlobal(256);
        _ppiReady = true;
        Console.WriteLine("ppiVe ready: slots=" + _slots + " block=" + _blkW + "x" + _blkH +
            " settle=" + _sleepMs + "ms full=" + _fullW + "x" + _fullH);
        return true;
    }

    // Test opposite borders on the uncropped panel. Keep the previous crop
    // through fades and require the same boundary on two different scan lines.
    private sealed class Border
    {
        private static readonly double[] Depth = {0.018, 0.065, 0.115, 0.155, 0.205, 0.255};
        public double Inset;
        private int depth, candidate = -1, votes, line;
        public void Probe(bool vertical, int zones)
        {
            // A bright edge rules out a solid black bar. Never infer a crop
            // from a dark scene or use inset samples to clear an existing crop.
            if (depth == 0 && Inset == 0)
            {
                int peak = EdgePeak(fallbackRgb, zones, vertical);
                if (peak >= 20 || peak <= 8)
                {
                    reusedProbes++;
                    // Uniform darkness only prompts a deeper, dedicated check.
                    Observe(peak >= 20 ? 1 : 0, peak <= 8 ? 2 : 0);
                    return;
                }
            }
            slotsKnown=false;
            dedicatedProbes++;
            Measure(vertical);
        }
        private void Measure(bool vertical)
        {
            double cross = line == 0 ? 0.36 : 0.64;
            int bright = 0, dark = 0;
            for (int first = 0; first < 2; first += _slots)
            {
                int count = Math.Min(_slots, 2 - first);
                for (int i = 0; i < count; i++)
                {
                    double pos = first+i == 0 ? Depth[depth] : 1-Depth[depth];
                    if (_pos(i,(int)((vertical ? cross : pos)*_fullW),(int)((vertical ? pos : cross)*_fullH)) < 0) return;
                }
                System.Threading.Thread.Sleep(tuning.SamplerDelay(_sleepMs));
                for (int i = 0; i < count; i++)
                {
                    if (_pix(i,_colBuf) < 0) return;
                    int peak = Math.Max(Marshal.ReadInt32(_colBuf),Math.Max(Marshal.ReadInt32(_colBuf,4),Marshal.ReadInt32(_colBuf,8))) >> 2;
                    if (peak <= 8) dark++;
                    if (peak >= 20) bright++;
                }
            }
            Observe(bright, dark);
        }
        private void Observe(int bright, int dark)
        {
            if (dark == 2 && depth+1 < Depth.Length) { depth++; return; }
            int observed = (depth == 0 ? bright > 0 : bright == 2) ? depth : -1;
            if (observed != candidate) { candidate = observed; votes = 0; }
            if (observed >= 0 && ++votes >= 2)
                Inset = observed == 0 ? 0 : Depth[observed];
            depth = 0;
            line ^= 1;
        }
    }
    internal static int EdgePeak(int[] rgb, int zones, bool vertical)
    {
        int peak = 0;
        int top = zones == 16 ? 5 : zones / 4;
        int first = vertical ? 0 : top;
        int end = vertical ? top : zones / 2;
        for (int i = first; i < end; i++)
            for (int channel = 0; channel < 3; channel++)
                peak = Math.Max(peak, Math.Max(rgb[i*3+channel], rgb[(i+zones/2)*3+channel]));
        return peak;
    }
    private static int reusedProbes, dedicatedProbes;
    private static readonly Border Rows = new Border(), Columns = new Border();

    private static readonly double[][] SpotFrac = new double[][] {
        new double[]{0.10,0.02}, new double[]{0.30,0.02}, new double[]{0.50,0.02}, new double[]{0.70,0.02}, new double[]{0.90,0.02},
        new double[]{0.98,0.15}, new double[]{0.98,0.50}, new double[]{0.98,0.85},
        new double[]{0.90,0.98}, new double[]{0.70,0.98}, new double[]{0.50,0.98}, new double[]{0.30,0.98}, new double[]{0.10,0.98},
        new double[]{0.02,0.85}, new double[]{0.02,0.50}, new double[]{0.02,0.15},
    };

    private static readonly int[] FullRegions = { 5, 3, 5, 3 };

    private static readonly int[] fallbackRgb = new int[SpotFrac.Length * 3];
    private static bool fallbackInitialized;
    private static int sampledZones;
    private static volatile Tuning tuning = new Tuning();
    private static bool hdr;
    private static long pictureRecoveryUntil;
    private static string recoveryFile;
    private static readonly int[] FourSpots = {2,6,10,14};
    private static readonly int[] EightSpots = {1,3,5,7,9,11,13,15};
    private static readonly int[] FourRegions = {1,1,1,1}, EightRegions = {2,2,2,2};
    private static int ClampByte(int value) { return value < 0 ? 0 : value > 255 ? 255 : value; }
    // Read opposite edges together, keeping RGB storage in clockwise strip order.
    private static readonly byte[] emptyColor = new byte[256];
    private static readonly byte[] samplerPixels = new byte[LedCount * 3];
    private static readonly int[] Clockwise = { 0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15 };
    private static readonly int[] FourOrder = { 0,2, 1,3 };
    private static readonly int[] EightOrder = { 0,4, 2,6, 1,5, 3,7 };
    private static readonly int[] FullOrder = { 2,10, 6,14, 0,8, 4,12, 5,13, 1,9, 7,15, 3,11 };
    internal static int[] SamplerOrder(int zones, bool interleave = true)
    {
        if (!interleave) return Clockwise;
        return zones == 4 ? FourOrder : zones == 8 ? EightOrder : FullOrder;
    }

    private static bool checkSampler;
    private static int checkedZones, largeChanges, largestChange;
    private static double edgeCoverageMs;
    private static int edgeCoverageCount;
    internal sealed class SlotValidator
    {
        internal int Delay=16, Rechecks, Rejected;
        private int strikes, quiet;
        internal void Reset() { Delay=16; strikes=quiet=Rechecks=Rejected=0; }
        internal static bool Suspicious(int previousDistance,int zoneDistance)
        {
            return zoneDistance>4 && (previousDistance<=12 || zoneDistance>=24);
        }
        internal void Observe(bool checkedAgain, bool mismatch)
        {
            if(checkedAgain) Rechecks++;
            if(mismatch)
            {
                Rejected++;quiet=0;
                if(++strikes>=2) { Delay=33;strikes=0; }
                return;
            }
            if(++quiet>=128) { quiet=strikes=0; Delay=16; }
        }
    }
    private static readonly SlotValidator validation=new SlotValidator();
    private static readonly int[] firstRead=new int[48], settled=new int[48], previousSlot=new int[48];
    private static bool slotsKnown;
    private static string lastSpeed;
    private static double lastRowInset,lastColumnInset;
    private static int Distance(int[] a,int i,int[] b,int j)
    {
        return Math.Max(Math.Abs(a[i]-b[j]),Math.Max(Math.Abs(a[i+1]-b[j+1]),Math.Abs(a[i+2]-b[j+2])));
    }
    private static void ReadSlots(int count,int[] dest)
    {
        for(int s=0;s<count;s++)
        {
            Marshal.Copy(emptyColor,0,_colBuf,256);
            if(_pix(s,_colBuf)<0)throw new InvalidOperationException("Color unavailable");
            for(int c=0;c<3;c++)dest[3*s+c]=ClampByte(Marshal.ReadInt32(_colBuf,4*c)>>2);
        }
    }
    private static void PpiVeFrame()
    {
        var config = tuning;
        int n = config.Fallback;
        bool adaptive=config.SamplerSpeed=="adaptive";
        if(sampledZones!=n || lastSpeed!=config.SamplerSpeed || lastRowInset!=Rows.Inset || lastColumnInset!=Columns.Inset)
            fallbackInitialized=false;
        if(!fallbackInitialized)
        {
            slotsKnown=false;
            validation.Reset();
            lastSpeed=config.SamplerSpeed;
            lastRowInset=Rows.Inset;lastColumnInset=Columns.Inset;
        }
        int[] indices = n==4 ? FourSpots : n==8 ? EightSpots : null;
        int[] counts = n==4 ? FourRegions : n==8 ? EightRegions : FullRegions;
        var order = SamplerOrder(n, config.InterleaveSampler != false);
        int coverage = config.InterleaveSampler != false ? 4 : n == 16 ? 14 : n - n/4 + 1;
        long start = checkSampler ? Stopwatch.GetTimestamp() : 0;
        var rgb = fallbackRgb;
        for (int base_ = 0; base_ < n; base_ += _slots)
        {
            int cnt = Math.Min(_slots, n - base_);
            for (int s = 0; s < cnt; s++)
            {
                int region = order[base_ + s];
                var spot = SpotFrac[indices == null ? region : indices[region]];
                int x = (int)((Columns.Inset + spot[0] * (1 - 2 * Columns.Inset)) * _fullW);
                int y = (int)((Rows.Inset + spot[1] * (1 - 2 * Rows.Inset)) * _fullH);
                if (_pos(s, x, y) < 0) throw new InvalidOperationException("Position unavailable");
            }
            int safe=Math.Max(33,_sleepMs);
            int wait=adaptive ? (!fallbackInitialized || !slotsKnown || validation.Delay==33 ? safe : 16) : config.SamplerDelay(_sleepMs);
            System.Threading.Thread.Sleep(wait);
            ReadSlots(cnt,firstRead);
            bool retry=false, mismatch=false;
            if(adaptive && wait<safe)
            {
                for(int s=0;s<cnt;s++)
                    retry |= SlotValidator.Suspicious(Distance(firstRead,3*s,previousSlot,3*s),
                        Distance(firstRead,3*s,rgb,3*order[base_+s]));
            }
            if(retry)
            {
                System.Threading.Thread.Sleep(safe-wait);
                ReadSlots(cnt,settled);
                for(int s=0;s<cnt;s++)mismatch |= Distance(firstRead,3*s,settled,3*s)>8;
            }
            if(adaptive)validation.Observe(retry,mismatch);
            var accepted=retry?settled:firstRead;
            for(int s=0;s<cnt;s++)
            {
                int dest=order[base_+s]*3;
                if(checkSampler && fallbackInitialized)
                {
                    int diff=Distance(accepted,s*3,rgb,dest);
                    checkedZones++;
                    if(diff>10)largeChanges++;
                    largestChange=Math.Max(largestChange,diff);
                }
                Array.Copy(accepted,s*3,rgb,dest,3);
            }
            Array.Copy(accepted,previousSlot,cnt*3);
            slotsKnown=cnt==Math.Min(n,_slots);
            if (base_ + cnt == n || fallbackInitialized) {
                var mapped = MapRegions(rgb, counts, config.InterpolateSampler, samplerPixels);
                if(config.SampleMode=="side") ApplySides(mapped);
                if(config.SampleMode=="accent" || config.SampleMode=="highlight")
                    SelectSideSamples(mapped, config.SampleMode=="accent");
                Publish(mapped);
                if (checkSampler && fallbackInitialized && base_ < coverage && base_ + cnt >= coverage)
                {
                    edgeCoverageMs += (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
                    edgeCoverageCount++;
                }
            }
        }
        sampledZones = n;
        fallbackInitialized = true;

    }

    internal static byte[] MapRegions(int[] rgb, int[] spotN, bool interpolate, byte[] destination = null)
    {
        // Map the measured regions to their physical edge in strip order.
        var leds = destination ?? new byte[LedCount * 3];
        var counts = SideLengths;
        int sp = 0, li = 0;
        for (int e = 0; e < 4; e++)
        {
            for (int i = 0; i < counts[e]; i++)
            {
                int si = sp + Math.Min(spotN[e] - 1, i * spotN[e] / counts[e]);
                double position = interpolate ? Math.Max(0, Math.Min(spotN[e] - 1,
                    (i + 0.5) * spotN[e] / counts[e] - 0.5)) : si - sp;
                int first = sp + (int)position;
                int second = Math.Min(sp + spotN[e] - 1, first + 1);
                double mix = position - (int)position;
                for (int channel = 0; channel < 3; channel++)
                    leds[li * 3 + channel] = (byte)Math.Round(rgb[first * 3 + channel] * (1 - mix) +
                        rgb[second * 3 + channel] * mix);
                li++;
            }
            sp += spotN[e];
        }
        return leds;
    }

    private const int LedCount = TopN + RightN + BottomN + LeftN;
    private const int TopN = 172, RightN = 97, BottomN = 172, LeftN = 97;

    private static string frameStatus;
    private static uint pictureSignature;
    private static int pictureWidth, pictureHeight;
    private static int zoneSampleFrame;
    private static double inputChroma, averagedChroma;
    private static double planeMilliseconds;

    private static bool TryReadSourceType(out int source)
    {
        source=0;
        try { return VconfGetInt("memory/system/source_type",out source)==0 && source>=0; }
        catch { return false; }
    }

    private static readonly PictureBorder PictureRows = new PictureBorder();
    private static readonly PictureBorder PictureColumns = new PictureBorder();

    internal sealed class PictureBorder
    {
        private int candidate, votes;
        public int Inset { get; private set; }
        public int Near, Far, EdgeY;

        public void Reset() { candidate = votes = Inset = 0; }

        // Scan each edge independently. Downscaling and uneven scene lighting
        // can put the first visible line at different depths on opposite sides.
        private static unsafe int Boundary(byte* edge, int step, int across, int pitch, int length, out int black)
        {
            int sum = 0;
            for (int i = 1; i <= 15; i++) sum += edge[(i * across / 16) * pitch];
            black = sum / 15;
            int threshold = Math.Max(24, Math.Min(36, black + 6));
            int run = 0;
            for (int depth = 0; depth < length / 4; depth++)
            {
                int bright = 0;
                for (int i = 1; i <= 15 && bright < 4; i++)
                    if (edge[depth * step + (i * across / 16) * pitch] > threshold) bright++;
                run = bright >= 4 ? run + 1 : 0;
                if (run == 2) return depth - 1;
            }
            return -1;
        }

        public unsafe void Scan(byte* luma, int stride, int length, int across, bool rows)
        {
            int step = rows ? stride : 1, pitch = rows ? 1 : stride;
            int nearY, farY;
            Near = Boundary(luma, step, across, pitch, length, out nearY);
            Far = Boundary(luma + (length - 1) * step, -step, across, pitch, length, out farY);
            EdgeY = Math.Max(nearY, farY);
            int observed = Math.Min(Near, Far);
            if (Near <= 1 && Near >= 0 || Far <= 1 && Far >= 0) observed = 0;
            else if (observed < 0 || Math.Abs(Near - Far) > Math.Max(4, length / 50))
            {
                votes = 0;
                return;
            }
            else observed = Math.Max(Near, Far);
            if ((observed == 0) != (candidate == 0) || Math.Abs(candidate - observed) > 2)
            {
                candidate = observed;
                votes = 0;
            }
            if (votes < 3 && ++votes == 3) Inset = candidate;
        }
    }

    // Only the native capture owner starts or joins this sampler. It must exit
    // before fallback reuses the Samsung positions and the native RGB buffer.
    private sealed class Hybrid
    {
        private readonly object gate = new object();
        private readonly int[] recent = new int[12], anchor = new int[12];
        private readonly byte[] output = new byte[LedCount*3];
        private byte[] plane;
        private uint signature;
        private long lastPlane;
        private double insetX, insetY;
        private int generation;
        private bool primed, corrected;
        private volatile bool stop;
        private System.Threading.Thread thread;
        internal volatile bool Failed;
        internal volatile int Sweeps, Corrections, Rebases;
        internal bool Fresh;
        internal void Native(byte[] pixels, double x, double y)
        {
            lock(gate)
            {
                bool moved = x!=insetX || y!=insetY;
                Fresh = plane==null || signature!=pictureSignature || moved;
                if (!Fresh && !Failed && (Stopwatch.GetTimestamp()-lastPlane)<Stopwatch.Frequency/4) return;
                if(moved || plane==null || MajorTransition(plane,pixels))
                {
                    primed=false;
                    Rebases++;
                }
                insetX=x; insetY=y;
                generation++;
                lastPlane=Stopwatch.GetTimestamp();
                signature=pictureSignature;
                plane=pixels;
                if (primed) Array.Copy(recent,anchor,12);
                corrected=false;
                Publish(pixels);
                if(thread==null)
                {
                    thread=new System.Threading.Thread(Run){IsBackground=true};
                    thread.Start();
                }
            }
        }
        internal void Stop()
        {
            stop=true;
            if(thread!=null) thread.Join();
        }
        private void Run()
        {
            var rgb=new int[12];
            try {
                while(!stop)
                {
                    int epoch;
                    double x,y;
                    lock(gate){epoch=generation;x=insetX;y=insetY;}
                    for(int pair=0;pair<2;pair++)
                    {
                        for(int slot=0;slot<2;slot++)
                        {
                            int edge=pair+2*slot;
                            var spot=SpotFrac[FourSpots[edge]];
                            int px=(int)((x+spot[0]*(1-2*x))*_fullW);
                            int py=(int)((y+spot[1]*(1-2*y))*_fullH);
                            if(_pos(slot,px,py)<0) throw new InvalidOperationException("position");
                        }
                        System.Threading.Thread.Sleep(tuning.SamplerDelay(_sleepMs));
                        if(stop)return;
                        for(int slot=0;slot<2;slot++)
                        {
                            Marshal.Copy(emptyColor,0,_colBuf,256);
                            if(_pix(slot,_colBuf)<0) throw new InvalidOperationException("pixel");
                            for(int c=0;c<3;c++)
                                rgb[(pair+2*slot)*3+c]=ClampByte(Marshal.ReadInt32(_colBuf,4*c)>>2);
                        }
                    }
                    lock(gate)
                    {
                        if(stop)return;
                        Sweeps++;
                        if(x!=insetX || y!=insetY)continue;
                        // A sweep straddling a native update may mix two scenes.
                        if(epoch!=generation)continue;
                        Array.Copy(rgb,recent,12);
                        if(!primed)
                        {
                            Array.Copy(rgb,anchor,12);
                            primed=true;
                            continue;
                        }
                        if(Stopwatch.GetTimestamp()-lastPlane>Stopwatch.Frequency/4)continue;
                        bool changed=Fuse(plane,anchor,rgb,output,tuning.SampleMode);
                        if(changed || corrected) Publish(changed?output:plane);
                        if(changed)Corrections++;
                        corrected=changed;
                    }
                }
            } catch(InvalidOperationException) {
                lock(gate){Failed=true;if(!stop)Publish(plane);}
            }
        }
    }

    // Use differences within one sensor's color space, never its absolute
    // brightness as a substitute for the native HDR/SDR conversion.
    internal static bool MajorTransition(byte[] previous,byte[] next)
    {
        int changed=0;
        for(int i=0;i<next.Length;i+=3)
        {
            int delta=Math.Max(Math.Abs(next[i]-previous[i]),
                Math.Max(Math.Abs(next[i+1]-previous[i+1]),Math.Abs(next[i+2]-previous[i+2])));
            if(delta>=40 && ++changed*8>=LedCount)return true;
        }
        return false;
    }

    internal static bool Fuse(byte[] baseline,int[] anchor,int[] rgb,byte[] output,string mode)
    {
        bool changed=false;
        Buffer.BlockCopy(baseline,0,output,0,baseline.Length);
        // A flash at one probe must not drive the strip. Taper the entire
        // RGB correction together so extreme deltas cannot introduce a tint.
        int peak=0;
        for(int j=0;j<12;j++)peak=Math.Max(peak,Math.Abs(rgb[j]-anchor[j]));
        if(peak>=120)return false;
        double trust=Math.Min(1,(120-peak)/56.0);
        for(int c=0;c<3;c++)
        {
            // Third strongest same-direction change controls the spatial
            // reach continuously. One noisy point cannot switch entire edges.
            int low=255, secondLow=255, high=-255, secondHigh=-255;
            for(int j=c;j<12;j+=3)
            {
                int d=rgb[j]-anchor[j];
                if(d<low){secondLow=low;low=d;} else secondLow=Math.Min(secondLow,d);
                if(d>high){secondHigh=high;high=d;} else secondHigh=Math.Max(secondHigh,d);
            }
            int first=0;
            for(int e=0;e<4;e++)
            {
                int length=SideLengths[e];
                int delta=rgb[3*e+c]-anchor[3*e+c];
                int support=delta>0?secondLow:-secondHigh;
                double confidence=Math.Min(1,Math.Max(0,(support-12)/64.0));
                int magnitude=Math.Max(0,Math.Abs(delta)-12);
                double step=Math.Sign(delta)*Math.Min(16,magnitude*0.25)*trust;
                if(magnitude>0)
                {
                    for(int i=0;i<length;i++)
                    {
                        double local=mode=="side"?0:Math.Max(0,1-4*Math.Abs((i+.5)/length-.5));
                        double weight=local+(1-local)*confidence;
                        int k=3*(first+i)+c;
                        output[k]=(byte)ClampByte(baseline[k]+(int)Math.Round(step*weight));
                        changed|=output[k]!=baseline[k];
                    }
                }
                first+=length;
            }
        }
        return changed;
    }

    private static Hybrid hybrid;
    private static void EndHybrid()
    {
        if(hybrid!=null){hybrid.Stop();hybrid=null;}
    }
    private static void PublishNative(byte[] pixels, int left, int top)
    {
        if(hybrid==null)Publish(pixels);
        else hybrid.Native(pixels,(double)left/pictureWidth,(double)top/pictureHeight);
    }

    private static unsafe bool ReadPlane()
    {
        var config = tuning;
        var frame = TizenAmbilight.VideoPlaneCapture.Capture();
        planeMilliseconds += frame.CaptureMs;
        if (!frame.HasFrame || frame.RetWidth < 384 || frame.RetHeight < 216 || frame.RetWidth > 960 || frame.RetHeight > 540)
        {
            frameStatus = frame.Status;
            return false;
        }
        if (pictureWidth != frame.W || pictureHeight != frame.H)
        {
            pictureWidth = frame.W;
            pictureHeight = frame.H;
            PictureRows.Reset();
            PictureColumns.Reset();
        }
        byte* luma = (byte*)TizenAmbilight.VideoPlaneCapture.LumaBuffer.ToPointer();
        byte* chroma = (byte*)TizenAmbilight.VideoPlaneCapture.ChromaBuffer.ToPointer();
        bool cropRows = config.Bars == "both" || config.Bars == "rows";
        bool cropColumns = config.Bars == "both" || config.Bars == "columns";
        if (cropRows) PictureRows.Scan(luma, frame.YStride, pictureHeight, pictureWidth, true);
        else PictureRows.Reset();
        if (cropColumns) PictureColumns.Scan(luma, frame.YStride, pictureWidth, pictureHeight, false);
        else PictureColumns.Reset();
        int left = cropColumns ? Math.Min(PictureColumns.Inset, pictureWidth / 4) : 0;
        int top = cropRows ? Math.Min(PictureRows.Inset, pictureHeight / 4) : 0;
        int width = pictureWidth - 2 * left, height = pictureHeight - 2 * top;
        uint fingerprint = 2166136261;
        for (int j=0;j<frame.YStride*frame.H;j+=251)
            fingerprint = unchecked((fingerprint ^ luma[j])*16777619);
        for (int j=0;j<frame.CStride*frame.H/2;j+=251)
            fingerprint = unchecked((fingerprint ^ chroma[j])*16777619);
        pictureSignature = fingerprint;
        bool measure = (++zoneSampleFrame % 32 == 0);
        int effectiveZones = config.EffectiveZones;
        var zoneColors = new byte[effectiveZones * 3];
        var pixels = new byte[LedCount * 3];
        var sampleY = new int[4];
        var sampleU = new int[4];
        var sampleV = new int[4];
        for (int zone = 0; zone < effectiveZones; zone++)
        {
            int i = zone * LedCount / effectiveZones;
            bool horizontal = i < TopN || (i >= TopN + RightN && i < LedCount - LeftN);
            int x, y, dx = 0, dy = 0;
            if (i < TopN) { x = left + (2*i+1)*width/(2*TopN); y = top+1; dy = 1; }
            else if (i < TopN+RightN) { y = top+(2*(i-TopN)+1)*height/(2*RightN); x = left+width-2; dx = -1; }
            else if (horizontal) { x = left+width-1-(2*(i-TopN-RightN)+1)*width/(2*BottomN); y = top+height-2; dy = -1; }
            else { y = top+height-1-(2*(i-LedCount+LeftN)+1)*height/(2*LeftN); x = left+1; dx = 1; }
            int lum=0, u=0, v=0;
            for (int sample=0; sample<4; sample++)
            {
                int depth = sample*config.Depth/4;
                int px=Math.Max(0,Math.Min(pictureWidth-1,x+dx*depth));
                int py=Math.Max(0,Math.Min(pictureHeight-1,y+dy*depth));
                int uv=(py/2)*frame.CStride+(px & ~1);
                int yValue=luma[py*frame.YStride+px];
                int uValue=chroma[uv], vValue=chroma[uv+1];
                sampleY[sample]=yValue;sampleU[sample]=uValue;sampleV[sample]=vValue;
                if (measure) inputChroma += Math.Sqrt((uValue-128)*(uValue-128)+(vValue-128)*(vValue-128));
            }
            AggregateSamples(config.SampleMode,sampleY,sampleU,sampleV,out lum,out u,out v);
            int l=298*(lum-64), cb=u-512, cr=v-512;
            if (measure) averagedChroma += Math.Sqrt(cb*cb+cr*cr);
            if (hdr)
            {
                // The reference patches established limited-range codes on this TV.
                int yy = Math.Max(0,Math.Min(255,(int)Math.Round((lum-64)*255.0/876)));
                int uu = 128+(int)Math.Round(cb*255.0/896);
                int vv = 128+(int)Math.Round(cr*255.0/896);
                TizenAmbilight.VideoPlaneCapture.YuvToRgb(yy,uu,vv,1,1,1,1,true,true,
                    out zoneColors[3*zone],out zoneColors[3*zone+1],out zoneColors[3*zone+2]);
            }
            else
            {
                zoneColors[3*zone]=Channel(l+459*cr);
                zoneColors[3*zone+1]=Channel(l-55*cb-136*cr);
                zoneColors[3*zone+2]=Channel(l+541*cb);
            }
        }
        for (int i=0;i<LedCount;i++)
        {
            int src = (i * effectiveZones / LedCount) * 3;
            pixels[3*i]=zoneColors[src];pixels[3*i+1]=zoneColors[src+1];pixels[3*i+2]=zoneColors[src+2];
        }
        if(config.SampleMode=="side") ApplySides(pixels);
        PublishNative(pixels,left,top);
        frameStatus = frame.W + "x" + frame.H + " video plane";
        return true;
    }

    private static void AggregateSamples(string sampleMode,int[] ys,int[] us,int[] vs,out int y,out int u,out int v)
    {
        bool accent = sampleMode == "accent";
        if (accent || sampleMode == "highlight")
        {
            int best = 0, bestScore = -1;
            for (int i = 0; i < ys.Length; i++) {
                int cb = us[i] - 128, cr = vs[i] - 128;
                int score = accent ? cb * cb + cr * cr : ys[i];
                if (score > bestScore) { bestScore = score; best = i; }
            }
            y = ys[best] * 4; u = us[best] * 4; v = vs[best] * 4;
            return;
        }
        if(sampleMode=="inner")
        {
            const int i=3;
            y=ys[i]*4;u=us[i]*4;v=vs[i]*4;
            return;
        }
        if(sampleMode=="median")
        {
            y=Median4(ys[0],ys[1],ys[2],ys[3])*4;
            u=Median4(us[0],us[1],us[2],us[3])*4;
            v=Median4(vs[0],vs[1],vs[2],vs[3])*4;
            return;
        }
        if(sampleMode=="weighted")
        {
            y=(ys[0]*4+ys[1]*3+ys[2]*2+ys[3]+5)/10*4;
            u=(us[0]*4+us[1]*3+us[2]*2+us[3]+5)/10*4;
            v=(vs[0]*4+vs[1]*3+vs[2]*2+vs[3]+5)/10*4;
            return;
        }
        if(sampleMode=="average"){
            // Reject an isolated, differently colored sample only when the other
            // three agree. Keep the ordinary mean for gradients and two-way splits.
            for(int odd=0;odd<4;odd++){
                int a=(odd+1)%4,b=(odd+2)%4,c=(odd+3)%4;
                int du=us[a]+us[b]+us[c], dv=vs[a]+vs[b]+vs[c];
                int x=3*us[odd]-du, z=3*vs[odd]-dv;
                if(x*x+z*z<9*32*32)continue;
                if(Math.Max(us[a],Math.Max(us[b],us[c]))-Math.Min(us[a],Math.Min(us[b],us[c]))>12 ||
                   Math.Max(vs[a],Math.Max(vs[b],vs[c]))-Math.Min(vs[a],Math.Min(vs[b],vs[c]))>12)continue;
                y=(4*(ys[a]+ys[b]+ys[c])+1)/3;
                u=(4*du+1)/3;v=(4*dv+1)/3;
                return;
            }
        }
        y=ys[0]+ys[1]+ys[2]+ys[3];
        u=us[0]+us[1]+us[2]+us[3];
        v=vs[0]+vs[1]+vs[2]+vs[3];
    }
    private static int Median4(int a,int b,int c,int d)
    {
        int low=Math.Min(Math.Min(a,b),Math.Min(c,d));
        int high=Math.Max(Math.Max(a,b),Math.Max(c,d));
        return (a+b+c+d-low-high+1)/2;
    }

    private static readonly int[] SideLengths = { TopN, RightN, BottomN, LeftN };
    // The fallback sampler has one depth per spot. Choose among spots on each side.
    private static void SelectSideSamples(byte[] pixels, bool accent)
    {
        int start = 0;
        foreach (int length in SideLengths) {
            int best = start, bestScore = -1;
            for (int i = start; i < start + length; i++) {
                int r = pixels[3*i], g = pixels[3*i+1], b = pixels[3*i+2];
                int score = accent ? Math.Max(r, Math.Max(g,b)) - Math.Min(r, Math.Min(g,b))
                                   : 54*r + 183*g + 19*b;
                if (score > bestScore) { bestScore = score; best = i; }
            }
            for (int i = start; i < start + length; i++)
                Buffer.BlockCopy(pixels, 3*best, pixels, 3*i, 3);
            start += length;
        }
    }
    private static void ApplySides(byte[] pixels)
    {
        int start = 0;
        foreach (int length in SideLengths) {
            for (int channel = 0; channel < 3; channel++) {
                int total = 0;
                for (int i = start; i < start + length; i++) total += pixels[3*i + channel];
                byte average = (byte)((total + length / 2) / length);
                for (int i = start; i < start + length; i++) pixels[3*i + channel] = average;
            }
            start += length;
        }
    }

    private static byte Channel(int scaled) { return (byte)Math.Max(0,Math.Min(255,(scaled+512)>>10)); }

    // The producer reuses its scratch buffer after publishing. The sender
    // takes a private snapshot under the same lock before applying smoothing.
    private static readonly object pictureLock = new object();
    private static readonly byte[] latestColors = new byte[LedCount * 3];
    private static long pictureSequence, pictureReadyTicks;
    private static volatile int meanSendDelayUs;

    private static void Publish(byte[] colors)
    {
        lock (pictureLock)
        {
            Buffer.BlockCopy(colors, 0, latestColors, 0, latestColors.Length);
            pictureReadyTicks = Stopwatch.GetTimestamp();
            pictureSequence++;
            System.Threading.Monitor.Pulse(pictureLock);
        }
    }

    private static void WaitForPicture(long rendered, int timeout)
    {
        lock (pictureLock)
        {
            if (pictureSequence == rendered) System.Threading.Monitor.Wait(pictureLock, timeout);
        }
    }
    private static string statusDir;
    private static DateTime futureHeartbeat;
    private static long futureHeartbeatSeen;

    internal static bool HasCaptureHeartbeat(string dir, DateTime? observedAt = null, long? monotonicNow = null)
    {
        if (String.IsNullOrEmpty(dir)) return false;
        try
        {
            if ((File.GetAttributes(dir) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                return false;
            var heartbeat = new FileInfo(Path.Combine(dir, "capture-heartbeat"));
            if (!heartbeat.Exists || (heartbeat.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return false;
            DateTime updated = heartbeat.LastWriteTimeUtc;
            double age = ((observedAt ?? DateTime.UtcNow) - updated).TotalSeconds;
            if (age >= 0) return age <= 8;

            // After a backward clock step, give the owner time to renew the
            // heartbeat. An unchanged future timestamp still expires.
            long now = monotonicNow ?? Stopwatch.GetTimestamp();
            if (updated != futureHeartbeat)
            {
                futureHeartbeat = updated;
                futureHeartbeatSeen = now;
            }
            return now - futureHeartbeatSeen <= 8L * Stopwatch.Frequency;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    internal static bool WriteRuntimeFile(string dir, string filename, string content)
    {
        if (String.IsNullOrEmpty(dir)) return false;
        try
        {
            var dirAttrs = System.IO.File.GetAttributes(dir);
            if ((dirAttrs & System.IO.FileAttributes.Directory) == 0 || (dirAttrs & System.IO.FileAttributes.ReparsePoint) != 0)
                return false;
            string target = System.IO.Path.Combine(dir, filename);
            if (System.IO.File.Exists(target) && (System.IO.File.GetAttributes(target) & System.IO.FileAttributes.ReparsePoint) != 0)
                return false;
            string tmp = System.IO.Path.Combine(dir, "." + filename + "." + Guid.NewGuid().ToString("N") + ".tmp");
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(content ?? "");
            try
            {
                using (var fs = new System.IO.FileStream(tmp, System.IO.FileMode.CreateNew, System.IO.FileAccess.Write, System.IO.FileShare.None))
                {
                    fs.Write(bytes, 0, bytes.Length);
                }
                System.IO.File.Move(tmp, target, true);
                return true;
            }
            catch
            {
                try { System.IO.File.Delete(tmp); } catch {}
                return false;
            }
        }
        catch (System.IO.IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
    private static void WriteStatus(string status)
    {
        if (String.IsNullOrEmpty(statusDir)) statusDir = AppContext.BaseDirectory;
        WriteRuntimeFile(statusDir, "rate.txt", status);
    }
    private static void WritePreview(string preview)
    {
        if (String.IsNullOrEmpty(statusDir)) statusDir = AppContext.BaseDirectory;
        WriteRuntimeFile(statusDir, "preview.b64", preview);
    }

    private static bool WantsPicture(Tuning config) { return config.Lighting == "screen" || config.Lighting == "screen-audio"; }

    private static volatile bool pictureFrameReady;
    internal static int NativeRetryDelay(int failures, bool samplerWorking)
    {
        if (failures < 3) return 0;
        if (!samplerWorking) return 500;
        return 5000 << Math.Min(2, failures - 3);
    }

    private static readonly object lifecycleLock=new object();
    private static readonly System.Collections.Generic.Queue<string> lifecycle=new System.Collections.Generic.Queue<string>();
    private static readonly int ownerPid=System.Diagnostics.Process.GetCurrentProcess().Id;
    private static void RecordLifecycle(string message)
    {
        if(checkSampler || String.IsNullOrEmpty(statusDir))return;
        lock(lifecycleLock)
        {
            if(lifecycle.Count>=20)lifecycle.Dequeue();
            lifecycle.Enqueue(DateTime.UtcNow.ToString("O")+" pid="+ownerPid+" "+message);
            WriteRuntimeFile(statusDir,"capture-lifecycle.txt",String.Join("\n",lifecycle)+"\n");
        }
    }
    private static void ReleasePicture()
    {
        pictureFrameReady=false;
        TizenAmbilight.VideoPlaneCapture.Release();
        RecordLifecycle("picture worker released");
    }
    private static void Capture(Func<bool> wanted)
    {
        RecordLifecycle("picture worker started");
        fallbackInitialized=false;
        try { CaptureLoop(wanted); }
        finally { EndHybrid(); }
    }

    private static void CaptureLoop(Func<bool> wanted)
    {
        bool ppiAvailable = PpiVeInit();
        int scans = 0, planeAttempts = 0, changed = 0, phase = 0;
        string samplerFailure = null;
        pictureFrameReady = false;

        frameStatus = TizenAmbilight.VideoPlaneCapture.Init();
        bool available = frameStatus == null;
        double deadline = 0;
        var uptime = Stopwatch.StartNew();
        double retryMs = 0, nextHdrRead = 0;
        string previousMode = null;
        bool recoveryWasActive = false, samplerWorking = false;
        string hdrFile = System.IO.Path.Combine(AppContext.BaseDirectory,"hdr-state");
        recoveryFile = System.IO.Path.Combine(AppContext.BaseDirectory,"picture-recovery-until");
        bool nativeLive=false;
        int consecutiveFailures = 0, planeErrors = 0, fallbackErrors = 0;
        int sourceType=0, candidateSource=0, candidateVotes=0, nativeReopens=0;
        bool haveSource=TryReadSourceType(out sourceType);
        double nextSourcePoll=0, nextInitRetry=0;
        double longestReadMs = 0;
        var window = Stopwatch.StartNew();
        var previous = new byte[LedCount * 3];
        long allocated = 0;
        int measured = 0;
        while (wanted())
        {
            lock(pictureLock) Buffer.BlockCopy(latestColors, 0, previous, 0, previous.Length);
            double started = uptime.Elapsed.TotalMilliseconds;
            if(started>=nextSourcePoll) {
                int observed;
                if(TryReadSourceType(out observed)) {
                    if(!haveSource) { sourceType=observed; haveSource=true; candidateVotes=0; }
                    else if(observed==sourceType) candidateVotes=0;
                    else if(candidateVotes>0 && observed==candidateSource) {
                        candidateVotes++;
                        if(candidateVotes>=2) {
                            EndHybrid();
                            int previousSource=sourceType;
                            sourceType=observed; candidateVotes=0;
                            frameStatus=TizenAmbilight.VideoPlaneCapture.Reset();
                            available=frameStatus==null;
                            nativeReopens++;
                            RecordLifecycle("input changed, reopened native session");
                            nextInitRetry=started+5000;
                            consecutiveFailures=0; fallbackInitialized=false; retryMs=0;
                            Console.WriteLine("TV source changed "+previousSource+" -> "+sourceType+"; reopened video-plane capture: "+(frameStatus??"ready"));
                        }
                    } else { candidateSource=observed; candidateVotes=1; }
                }
                nextSourcePoll=started+250;
            }
            if(!available && started>=nextInitRetry) {
                frameStatus=TizenAmbilight.VideoPlaneCapture.Init();
                available=frameStatus==null;
                nextInitRetry=started+5000;
            }
            if (started >= nextHdrRead)
            {
                var old = tuning;
                tuning = Tuning.Read(old);
                if (old.Fallback != tuning.Fallback || old.EffectiveZones != tuning.EffectiveZones) fallbackInitialized = false;
                TizenAmbilight.VideoPlaneCapture.HdrPeakNits = tuning.Reference;
                try {
                    long recoveryDeadline;
                    if(long.TryParse(System.IO.File.ReadAllText(recoveryFile).Trim(),out recoveryDeadline))
                        pictureRecoveryUntil=recoveryDeadline;
                    else pictureRecoveryUntil=0;
                } catch(System.IO.IOException) { pictureRecoveryUntil=0; }
                try { hdr = System.IO.File.ReadAllText(hdrFile).Trim() == "1"; }
                catch (System.IO.IOException) {}
                if(tuning.Hdr!="auto") hdr=tuning.Hdr=="on";
                if(tuning.Bars=="off" || tuning.Bars=="columns") Rows.Inset=0;
                if(tuning.Bars=="off" || tuning.Bars=="rows") Columns.Inset=0;
                nextHdrRead = started + 1000;
            }
            uint oldSignature = pictureSignature;
            bool samplerOnly = tuning.Source=="sampler";
            bool pictureRecovery = pictureRecoveryUntil > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (previousMode != tuning.Source || (pictureRecovery && !recoveryWasActive))
            {
                retryMs = 0;
                consecutiveFailures = 0;
            }
            previousMode = tuning.Source;
            recoveryWasActive = pictureRecovery;
            bool attempt = !samplerOnly && available && started >= retryMs;
            bool combine = attempt && tuning.Source=="hybrid" && ppiAvailable && _slots>=2;
            if(!combine)EndHybrid();
            else if(hybrid==null)hybrid=new Hybrid();
            if(!wanted())break;
            bool full = attempt && ReadPlane();
            if(!wanted())break;
            if(!full)EndHybrid();
            if (attempt)
            {
                planeAttempts++;
                longestReadMs = Math.Max(longestReadMs, uptime.Elapsed.TotalMilliseconds - started);
                if (full) {
                    if(!nativeLive)RecordLifecycle("native frame received");
                    nativeLive=true;
                    pictureFrameReady = true;
                    samplerFailure = null;
                    consecutiveFailures = 0; fallbackInitialized = false;
                    if(pictureRecoveryUntil!=0) {
                        pictureRecoveryUntil=0;
                        try { System.IO.File.Delete(recoveryFile); } catch(System.IO.IOException) {}
                    }
                }
                else
                {
                    planeErrors++;
                    consecutiveFailures++;
                    nativeLive=false;
                    // A timeout is not a new input. Keep the existing session
                    // and retry with backoff instead of cycling the library.
                    if(consecutiveFailures==3)RecordLifecycle("native retry backoff: "+frameStatus);
                    double delay = NativeRetryDelay(consecutiveFailures, ppiAvailable && !pictureRecovery &&
                        (samplerWorking || consecutiveFailures == 3));
                    retryMs = uptime.Elapsed.TotalMilliseconds + delay;
                }
            }
            bool sampled = false;
            if (ppiAvailable && !full && UseSampler(samplerOnly, pictureRecovery, available, consecutiveFailures))
            {
                try {
                    long before = checkSampler ? GC.GetAllocatedBytesForCurrentThread() : 0;
                    PpiVeFrame();
                    if (checkSampler && ++measured > 2)
                        allocated += GC.GetAllocatedBytesForCurrentThread() - before;
                    sampled=true;
                }
                catch (InvalidOperationException e) {
                    fallbackInitialized=false;
                    fallbackErrors++;
                    pictureFrameReady=false;
                    samplerFailure="TV color sampler failed: "+e.Message;
                }
                samplerWorking = sampled;
                if(sampled) { pictureFrameReady=true; samplerFailure=null; }
                else retryMs = Math.Min(retryMs, uptime.Elapsed.TotalMilliseconds + 500);
            }
            else if(!full && !ppiAvailable && (samplerOnly || !available || consecutiveFailures >= 3))
            {
                pictureFrameReady=false;
                samplerFailure="TV color sampler unavailable: "+_ppiInitError;
            }
            bool difference = false;
            if(sampled) lock(pictureLock)
                for (int i=0;i<latestColors.Length && !difference;i++)
                    difference=latestColors[i]!=previous[i];
            if (full || sampled)
            {
                scans++;
                if (full ? oldSignature != pictureSignature : difference) changed++;
            }
            if (sampled && phase % 8 == 0 && (tuning.Bars=="both" || tuning.Bars=="rows")) Rows.Probe(true, sampledZones);
            if (sampled && phase % 8 == 4 && (tuning.Bars=="both" || tuning.Bars=="columns")) Columns.Probe(false, sampledZones);
            phase = (phase + 1) % 8;
            if(full && hybrid!=null)
            {
                // Repeated buffers are cheap. After a changed frame the TV
                // typically repeats it for ~48 ms. Keep a minimum interval between polls.
                double period=1000.0/60;
                deadline=Math.Max(started+period,uptime.Elapsed.TotalMilliseconds+(hybrid.Fresh?42:2));
            }
            else deadline += 1000.0 / (full ? 60 : 25);
            double remaining = deadline - uptime.Elapsed.TotalMilliseconds;
            if (remaining < -20) deadline = uptime.Elapsed.TotalMilliseconds;
            if (remaining > 0) System.Threading.Thread.Sleep((int)Math.Ceiling(remaining));
            if (window.ElapsedMilliseconds < 5000) continue;
            string status = String.Format("{0}, {1} slots at {2} ms, {7} regions, capture {3:F2}/s, changed {4:F2}/s, {8} output target, top/bottom inset {5:P1}, side inset {6:P1}, plane read {9:F1}ms",
                samplerOnly ? "Selected TV sampler" : frameStatus, _slots, sampled && tuning.SamplerSpeed=="adaptive" && validation.Delay==16 ? 16 : tuning.SamplerDelay(_sleepMs), scans / window.Elapsed.TotalSeconds, changed / window.Elapsed.TotalSeconds, full ? (tuning.Bars=="both" || tuning.Bars=="rows" ? (double)PictureRows.Inset / pictureHeight : 0) : Rows.Inset, full ? (tuning.Bars=="both" || tuning.Bars=="columns" ? (double)PictureColumns.Inset / pictureWidth : 0) : Columns.Inset, full ? tuning.EffectiveZones : tuning.Fallback, tuning.SendHz, planeAttempts == 0 ? 0 : planeMilliseconds / planeAttempts);
            status += String.Format(", plane errors {0}, fallback errors {1}, longest read {2:F0} ms, UDP errors {3}",
                planeErrors, fallbackErrors, longestReadMs, System.Threading.Interlocked.CompareExchange(ref udpErrors,0,0));
            status += String.Format(", sample to UDP {0:F2} ms", meanSendDelayUs / 1000.0);
            if (full && (tuning.Bars=="both" || tuning.Bars=="rows"))
                status += ", top/bottom boundaries " + PictureRows.Near + "/" + PictureRows.Far + " px, edge Y " + PictureRows.EdgeY;
            status += ", WLED " + tuning.Wled;
            status += ", TV input " + (haveSource ? sourceType.ToString() : "unknown") + ", capture reopens " + nativeReopens;
            if(tuning.Source=="hybrid" && full)
                status += hybrid==null || hybrid.Failed ? ", Hybrid unavailable, native only" :
                    ", Hybrid active, edge sweeps " + hybrid.Sweeps + ", corrections " + hybrid.Corrections + ", scene rebases " + hybrid.Rebases;
            if (ppiAvailable) status += ", sampler API " + _ppiFamily;
            if(sampled && tuning.SamplerSpeed=="adaptive")
                status+=", adaptive wait "+(validation.Delay==33?Math.Max(33,_sleepMs):16)+" ms, rechecks "+validation.Rechecks+", rejected "+validation.Rejected;
            if (sampled) status += tuning.InterleaveSampler != false ? ", interleaved" : ", clockwise";
            if (sampled) status += tuning.InterpolateSampler ? ", sampler interpolation on" : ", sampler interpolation off";
            if (sampled && !samplerOnly && consecutiveFailures >= 3)
                status += ", native retry in " + Math.Max(0, (retryMs - uptime.Elapsed.TotalMilliseconds) / 1000).ToString("F1") + "s";
            if(samplerFailure!=null) status += ", " + samplerFailure + ", output suspended until a fresh frame";
            else status += full ? (hdr ? ", HDR10 PQ BT.2020" : ", SDR BT.709") :
                pictureRecovery ? ", trying full-picture recovery" : sampled ? ", TV sampled RGB" : ", waiting for picture capture";
            status += ", saturation " + tuning.Saturation + "%, smoothing " + tuning.Smooth + " ms, blending " + tuning.Blend + "%, glow " + tuning.Glow + "%" + ", sampling " + tuning.SampleMode;
            if (inputChroma > 0) status += String.Format(", zone chroma cancellation {0:F1}%",100*Math.Max(0,1-averagedChroma/inputChroma));
            if (tuning.Lighting == "screen-audio") status += ", " + TvAudioCapture.Status(tuning);
            inputChroma = averagedChroma = 0;
            longestReadMs = 0;
            planeMilliseconds = 0;
            changed = 0;
            if (WantsPicture(tuning))
                WriteStatus(status);
            scans = 0;
            planeAttempts = 0;
            window.Restart();
        }
        if (checkSampler && measured > 2)
            Console.WriteLine("Sampler bytes/sweep {0:F1}, border probes reused {1}, dedicated {2}",
                (double)allocated / (measured - 2), reusedProbes, dedicatedProbes);
    }

    private static int Main(string[] args)
    {
        for(int i=0;i<args.Length;i++)
        {
            if(args[i]=="--check-output")
            {
                var test = new Tuning { Smooth=1000, Glow=20, Blend=100 };
                var strip = new StripPixel[5];
                strip[4].PictureSample = -1;
                var rgb = new byte[15];
                var filter = new OutputFilter(rgb, 0);
                filter.Render(rgb, strip, test, 1000);
                if (rgb[0]!=32 || rgb[12]!=0) return 3;
                Array.Clear(rgb, 0, rgb.Length);
                filter.Render(rgb, strip, test, 20000);
                if (rgb[0]!=51 || rgb[11]!=51) return 4;
                test.Glow=0;
                Array.Clear(rgb, 0, rgb.Length);
                rgb[0]=rgb[3]=rgb[8]=rgb[11]=240;
                filter.Render(rgb, strip, test, 40000);
                if (rgb[0]!=120 || rgb[11]!=120 || rgb[1]!=0 || rgb[12]!=0) return 5;
                test.Blend=0;
                Array.Clear(rgb, 0, rgb.Length);
                rgb[0]=240;
                filter.Render(rgb, strip, test, 60000);
                if (rgb[0]!=240 || rgb[3]!=0) return 6;
                test.Smooth=0;
                test.Glow=20;
                Array.Clear(rgb, 0, rgb.Length);
                filter.Render(rgb, strip, test, 60000);
                if (rgb[0]!=51 || rgb[11]!=51 || rgb[12]!=0) return 7;
                var gains=new Tuning {Red=150,Green=100,Blue=100,Gamma=100,Brightness=100,Saturation=100};
                gains.BuildCurve();
                byte[] highlights={220,110,55,255,128,64};
                gains.Apply(highlights);
                if(highlights[0]>=highlights[3] || highlights[3]>=255 || Math.Abs(highlights[3]-3*highlights[4])>2)return 8;
                int yy,uu,vv;
                AggregateSamples("average",new[]{90,90,90,30},new[]{100,100,100,190},new[]{170,170,170,60},out yy,out uu,out vv);
                if(yy!=360 || uu!=400 || vv!=680)return 9;
                AggregateSamples("average",new[]{90,90,30,30},new[]{100,100,190,190},new[]{170,170,60,60},out yy,out uu,out vv);
                if(yy!=240 || uu!=580 || vv!=460)return 10;
                byte r,g,b,last=0;
                for(int code=0;code<256;code++){
                    TizenAmbilight.VideoPlaneCapture.YuvToRgb(code,128,128,1,1,1,1,true,true,out r,out g,out b);
                    if(r<last || Math.Abs(r-g)>1 || Math.Abs(g-b)>1)return 11;
                    last=r;
                }
                TizenAmbilight.VideoPlaneCapture.YuvToRgb(95,103,158,1,1,1,1,true,true,out r,out g,out b);
                // This saturated red is outside BT.709. Both secondary channels
                // start negative in linear RGB, so test red dominance only.
                if(r<220 || g>50 || b>50)return 12;
                TizenAmbilight.VideoPlaneCapture.YuvToRgb(95,118,140,1,1,1,1,true,true,out r,out g,out b);
                if(Math.Abs(r-167)>2 || Math.Abs(g-86)>2 || Math.Abs(b-67)>2)return 13;
                foreach(int count in new[]{6,36,538,4096}){
                    int bands=0,gaps=0,previousLevel=0;
                    for(int led=0;led<count;led++){
                        int level=GrayStep(led,count);
                        if(level!=previousLevel){
                            if(level==0)gaps++;
                            else if(level!=GrayLevels[bands++])return 14;
                        }
                        previousLevel=level;
                    }
                    if(bands!=6 || (count>=36 && gaps!=6))return 15;
                }
                var savedWhite=TizenAmbilight.VideoPlaneCapture.HdrPeakNits;
                var standard=HdrSteps(203);
                var bright=HdrSteps(1000);
                for(int band=0;band<standard.Length;band++){
                    if(standard[band]<=bright[band] || (band>0 && standard[band]<=standard[band-1]))return 16;
                }
                if(savedWhite!=TizenAmbilight.VideoPlaneCapture.HdrPeakNits)return 17;
                var testLayout=new Tuning {Leds=12,TopCount=4,RightCount=2,BottomCount=4,LeftCount=2,StartCorner="top-left",Direction="normal"};
                var mapped=MapStrip(testLayout);
                for(int led=0;led<12;led++){
                    byte[] edge=new byte[3];
                    EdgeColor(edge,0,mapped[led],testLayout);
                    if(edge[0]!=(led<4||led>=10?160:0) || edge[1]!=(led>=4&&led<6||led>=10?160:0) ||
                       edge[2]!=(led>=6&&led<10?160:0))return 21;
                }
                testLayout.CornerGap=1;
                var inset=MapStrip(testLayout);
                if(inset[0].PictureSample!=TopN/4 || inset[3].PictureSample!=3*TopN/4 ||
                   inset[4].PictureSample!=TopN+3*RightN/8)return 22;
                Console.WriteLine("Four edge colors passed");
                Console.WriteLine("HDR reference and PQ steps passed");
                Console.WriteLine("Six gray bands and separators passed");
                Console.WriteLine("HDR gray ramp, warm patch, gain shoulder and sampling passed");
                Console.WriteLine("Output fade, glow, blend and disabled edge passed");
                return 0;
            }
            if(args[i]=="--check-platform") {
                if(IntPtr.Size!=4 || !BitConverter.IsLittleEndian) { Console.Error.WriteLine("32-bit little-endian runtime required"); return 2; }
                return 0;
            }
            if(args[i]=="--status-dir" && i+1<args.Length) statusDir=args[++i];
        }
        if(IntPtr.Size!=4 || !BitConverter.IsLittleEndian) { Console.Error.WriteLine("32-bit little-endian runtime required"); return 2; }
        if (Array.IndexOf(args, "--check-sampler") >= 0)
        {
            if (String.IsNullOrEmpty(statusDir)) return 2;
            tuning = Tuning.Read(tuning);
            Publish(new byte[LedCount * 3]);
            checkSampler = true;
            var duration = Stopwatch.StartNew();
            try { Capture(() => duration.ElapsedMilliseconds < 18000); }
            finally { TizenAmbilight.VideoPlaneCapture.Release(); }
            if (edgeCoverageCount > 0)
                Console.WriteLine("First update on all edges: {0:F2} ms over {1} sweeps", edgeCoverageMs / edgeCoverageCount, edgeCoverageCount);
            Console.WriteLine("Zone comparisons {0}, jumps above 10 {1}, largest {2}, rechecks {3}, rejected {4}",
                checkedZones,largeChanges,largestChange,validation.Rechecks,validation.Rejected);
            return pictureFrameReady ? 0 : 1;
        }
        if (!HasCaptureHeartbeat(statusDir))
        {
            Console.Error.WriteLine("Capture owner heartbeat missing or expired");
            return 1;
        }
        TvAudioCapture.Binding = new PlaybackBinding(statusDir);
        TvAudioCapture.PlaybackDevice("/proc/asound", TvAudioCapture.Binding);
        tuning = Tuning.Read(tuning);
        Publish(new byte[LedCount * 3]);
        var pictureWorker = new PictureWorker(Capture, ReleasePicture);
        EventHandler shutdown = (sender,args) => pictureWorker.Shutdown();
        AppDomain.CurrentDomain.ProcessExit += shutdown;
        RecordLifecycle("helper started");
        try { return RunOutput(pictureWorker); }
        finally
        {
            pictureWorker.Shutdown();
            AppDomain.CurrentDomain.ProcessExit -= shutdown;
            TvAudioCapture.Update(false,tuning,false);
            RecordLifecycle("helper stopped");
        }
    }

    private static int RunOutput(PictureWorker pictureWorker)
    {
        var current = new double[latestColors.Length];
        var picturePixels = new byte[current.Length];
        var target = new byte[current.Length];
        long rendered = 0, timed = 0, renderedReady = 0;
        long delayTicks = 0;
        int delayCount = 0;
        var delayWindow = Stopwatch.StartNew();
        var pixels = new byte[tuning.Leds * 3];
        Tuning mappedConfig = null;
        OutputFilter outputFilter = null;
        StripPixel[] layout = null;
        var clock = Stopwatch.StartNew();
        double nextPreview = 0;
        string patternFile=Path.Combine(statusDir,"calibration");
        byte[] pattern=null;
        double previous = 0;
        double next = 0;
        double nextConfigRead = 0;
        double nextHeartbeatCheck = 0;
        double nextAudioStatus = 0, nextAudioSourcePoll = 0;
        int activeAudioSource = -1, previousObservation = -1;
        double transitionStart = -1000;
        string lastLighting = null, lastReaction = null;
        var transitionFrom = new byte[pixels.Length];
        var pictureGain = new double[tuning.Leds];
        var gainFrom = new double[tuning.Leds];
        using (var udp = new UdpClient())
        {
            System.Net.IPEndPoint endpoint = null;
            string destination = null;
            while (true)
            {
                double now = clock.Elapsed.TotalMilliseconds;
                if (now >= nextHeartbeatCheck)
                {
                    if (!HasCaptureHeartbeat(statusDir))
                    {
                        RecordLifecycle("heartbeat ended, draining capture");
                        return 0;
                    }
                    nextHeartbeatCheck = now + 250;
                }
                if (now >= nextConfigRead)
                {
                    tuning = Tuning.Read(tuning);
                    pattern=ReadPattern(patternFile,tuning,tuning==mappedConfig?layout:MapStrip(tuning));
                    nextConfigRead = now + 200;
                }
                var config = tuning;
                if (config != mappedConfig)
                {
                    layout = MapStrip(config);
                    mappedConfig = config;
                    if (pixels.Length != config.Leds * 3)
                    {
                        pixels = new byte[config.Leds * 3];
                        transitionFrom = new byte[pixels.Length];
                        pictureGain = new double[config.Leds];
                        gainFrom = new double[config.Leds];
                        lastLighting = null;
                        transitionStart = now;
                    }
                }
                bool filterOutput = (config.Blend > 0 || config.Glow > 0) && WantsPicture(config);
                if (!filterOutput) outputFilter = null;
                else if (outputFilter == null || outputFilter.Length != pixels.Length) outputFilter = new OutputFilter(pixels, now);
                string reaction = config.AudioReaction;
                if (config.Lighting != lastLighting || reaction != lastReaction)
                {
                    if (config.Lighting == "screen-audio")
                    {
                        if (lastLighting == "screen-audio") Array.Copy(pictureGain, gainFrom, config.Leds);
                        else for (int i = 0; i < gainFrom.Length; i++) gainFrom[i] = 1;
                    }
                    else Buffer.BlockCopy(pixels, 0, transitionFrom, 0, pixels.Length);
                    transitionStart = now;
                    lastLighting = config.Lighting;
                    lastReaction = reaction;
                }
                double mix = Math.Min(1, (now - transitionStart) / 180);
                mix = mix * mix * (3 - 2 * mix);
                pictureWorker.Update(config.HasTarget && WantsPicture(config));
                if (!config.HasTarget)
                {
                    TvAudioCapture.Update(false, config, false);
                    System.Threading.Thread.Sleep(250);
                    continue;
                }
                bool wantsAudio = config.Lighting == "tv-audio" || config.Lighting == "screen-audio";
                bool sourceChanged = false;
                if (wantsAudio && now >= nextAudioSourcePoll)
                {
                    nextAudioSourcePoll = now + 500;
                    int observed;
                    if (TryReadSourceType(out observed))
                    {
                        if (observed == previousObservation)
                        {
                            sourceChanged = activeAudioSource >= 0 && activeAudioSource != observed;
                            activeAudioSource = observed;
                        }
                        previousObservation = observed;
                    }
                }
                if (!wantsAudio) activeAudioSource = previousObservation = -1;
                var audio = TvAudioCapture.Update(wantsAudio, config, sourceChanged);
                if (config.Lighting != "screen" && config.Lighting != "tv-audio" && config.Lighting != "screen-audio")
                {
                    string effectStatus = "Effect active: " + config.Lighting;
                    WriteStatus(effectStatus);
                }
                if (config.Lighting == "tv-audio")
                {
                    RenderReaction(pixels, layout, now, config, audio, false);
                    config.ApplyAudio(pixels);
                    if (now >= nextAudioStatus)
                    {
                        WriteStatus("TV audio sync active, " + TvAudioCapture.Status(config));
                        nextAudioStatus = now + 1000;
                    }
                }
                else
                {
                    double blend = config.Smooth == 0 ? 1 : 1 - Math.Exp(-(now - previous) / config.Smooth);
                    previous = now;
                    lock (pictureLock)
                    {
                        if (rendered != pictureSequence)
                        {
                            Buffer.BlockCopy(latestColors, 0, target, 0, target.Length);
                            renderedReady = pictureReadyTicks;
                            rendered = pictureSequence;
                        }
                    }
                    if (filterOutput || config.Smooth == 0)
                    {
                        Buffer.BlockCopy(target, 0, picturePixels, 0, target.Length);
                        Array.Copy(target, current, target.Length);
                    }
                    else for (int i = 0; i < current.Length; i++)
                    {
                        current[i] += (target[i] - current[i]) * blend;
                        picturePixels[i] = (byte)Math.Round(current[i]);
                    }
                    config.Apply(picturePixels);
                    for (int i = 0; i < layout.Length; i++)
                    {
                        int sample = layout[i].PictureSample;
                        if (sample < 0) Array.Clear(pixels, i * 3, 3);
                        else Buffer.BlockCopy(picturePixels, sample * 3, pixels, i * 3, 3);
                    }
                    if (config.Lighting == "screen-audio")
                        RenderReaction(pixels, layout, now, config, audio, true, pictureGain, gainFrom, mix);
                }
                if (mix < 1 && config.Lighting != "screen-audio")
                {
                    for (int i = 0; i < pixels.Length; i++)
                        pixels[i] = (byte)Math.Round(transitionFrom[i] + mix * (pixels[i] - transitionFrom[i]));
                }
                if (filterOutput) outputFilter.Render(pixels, layout, config, now);
                int port = config.Protocol=="dnrgb" ? 21324 : 4048;
                try {
                    bool previewDue = now >= nextPreview;
                    byte[] preview = previewDue ? new byte[48 * 3] : null;
                    bool pictureReadyForOutput = config.Sync && (pattern!=null || !WantsPicture(config) || pictureFrameReady);
                    if (config.Wled != "127.0.0.1" && pictureReadyForOutput)
                    {
                        if (endpoint == null || destination != config.Wled || endpoint.Port != port)
                        {
                            endpoint = new System.Net.IPEndPoint(System.Net.IPAddress.Parse(config.Wled),port);
                            destination = config.Wled;
                        }
                        // Keep the actual capture and smoothing buffers warm during calibration.
                        var outgoing=pattern??pixels;
                        SendDdp(udp, endpoint, outgoing, config, preview);
                        if (WantsPicture(config) && rendered != timed)
                        {
                            delayTicks += Stopwatch.GetTimestamp() - renderedReady;
                            delayCount++;
                            timed = rendered;
                            if (delayWindow.ElapsedMilliseconds >= 3000)
                            {
                                meanSendDelayUs = (int)(delayTicks * 1000000.0 / Stopwatch.Frequency / delayCount);
                                delayTicks = 0;
                                delayCount = 0;
                                delayWindow.Restart();
                            }
                        }
                    }
                    if (previewDue) {
                        nextPreview = now + (wantsAudio ? 250 : 1000);
                        string snapshot = pictureReadyForOutput ? Convert.ToBase64String(preview) : "";
                        if (wantsAudio)
                            snapshot += "\n" + AudioAnalyzer.Frame.Meter(audio.Bass) + "," +
                                AudioAnalyzer.Frame.Meter(audio.Mid) + "," + AudioAnalyzer.Frame.Meter(audio.Treble);
                        WritePreview(snapshot);
                    }
                }
                catch (SocketException) { System.Threading.Interlocked.Increment(ref udpErrors); }
                if (config.ImmediatePicture && WantsPicture(config))
                {
                    // A fresh picture wakes the sender. Timeouts still drive audio, smoothing and config reads.
                    double interval = config.Lighting == "screen" && config.Smooth == 0 && mix >= 1
                        ? 100 : 1000.0 / config.SendHz;
                    int timeout = (int)Math.Ceiling(now + interval - clock.Elapsed.TotalMilliseconds);
                    if (timeout > 0) WaitForPicture(rendered, timeout);
                    next = clock.Elapsed.TotalMilliseconds;
                    continue;
                }
                next += 1000.0 / config.SendHz;
                double remaining = next - clock.Elapsed.TotalMilliseconds;
                if (remaining > 0) System.Threading.Thread.Sleep((int)Math.Ceiling(remaining));
                else next = clock.Elapsed.TotalMilliseconds;
            }
        }
    }
    // Indexed in controller order, with coordinates in the installed TV layout.
    // Two circular box passes give a triangular blur in linear time.
    private sealed class OutputFilter
    {
        readonly double[] current, work, blurred;
        readonly int[] offsets;
        double previous;
        public int Length { get { return current.Length; } }
        public OutputFilter(byte[] pixels, double now)
        {
            current = new double[pixels.Length];
            Array.Copy(pixels, current, pixels.Length);
            work = new double[pixels.Length];
            blurred = new double[pixels.Length];
            offsets = new int[pixels.Length / 3];
            previous = now;
        }

        static void Blur(double[] src, double[] dst, int n, int width)
        {
            for (int c = 0; c < 3; c++)
            {
                double sum = 0;
                int left = n - width / 2;
                for (int j = 0; j < width; j++) sum += src[((left+j)%n)*3+c];
                for (int j = 0; j < n; j++, left++)
                {
                    dst[3*j+c] = sum / width;
                    sum += src[((left+width)%n)*3+c] - src[(left%n)*3+c];
                }
            }
        }

        public void Render(byte[] pixels, StripPixel[] layout, Tuning t, double now)
        {
            double alpha = t.Smooth == 0 ? 1 : 1 - Math.Exp(-(now-previous)/t.Smooth);
            previous = now;
            int n = 0;
            for (int i = 0; i < layout.Length; i++)
            {
                if (layout[i].PictureSample < 0)
                {
                    Array.Clear(pixels, i*3, 3);
                    Array.Clear(current, i*3, 3);
                    continue;
                }
                offsets[n] = i*3;
                for (int c = 0; c < 3; c++) work[3*n+c] = pixels[3*i+c];
                n++;
            }
            if (n == 0) return;
            int width = Math.Min(n, 1 + 2*(n*t.Blend*t.Blend/20000));
            if (width > 1)
            {
                Blur(work, blurred, n, width);
                Blur(blurred, work, n, width);
            }
            double floor = 255.0*t.Brightness*t.Glow/10000;
            for (int i = 0; i < n; i++)
            {
                int j = 3*i;
                double peak = Math.Max(work[j], Math.Max(work[j+1], work[j+2]));
                // Fade toward calibrated neutral on black, without amplifying noise.
                double fill = Math.Max(0, floor-peak);
                for (int c = 0; c < 3; c++)
                {
                    int k = offsets[i]+c;
                    int gain = c == 0 ? t.Red : c == 1 ? t.Green : t.Blue;
                    double target = Math.Min(255, work[j+c]+fill*gain/100);
                    current[k] += (target-current[k])*alpha;
                    pixels[k] = (byte)Math.Round(current[k]);
                }
            }
        }
    }

    private struct StripPixel
    {
        public int PictureSample;
        public double RadialPosition;
        public double PerimeterPosition;
    }

    private static StripPixel[] MapStrip(Tuning config)
    {
        int[] counts = { config.TopCount, config.RightCount, config.BottomCount, config.LeftCount };
        bool?[] enabled = { config.Top, config.Right, config.Bottom, config.Left };
        int corner = config.StartCorner == "top-left" ? 0 :
            config.StartCorner == "top-right" ? counts[0] :
            config.StartCorner == "bottom-right" ? counts[0] + counts[1] : config.Leds - counts[3];
        bool reverse = config.Direction == "reverse";
        // Equal LED pitch makes opposite edge counts two estimates of one dimension.
        // A missing pair provides no estimate for that axis; use the TV aspect then.
        double width = MeanInstalledLength(config.TopCount, config.BottomCount);
        double height = MeanInstalledLength(config.RightCount, config.LeftCount);
        int gap = config.CornerGap;
        if (width > 0) width += 2 * gap;
        if (height > 0) height += 2 * gap;
        if (width == 0) width = height * 16 / 9;
        if (height == 0) height = width * 9 / 16;
        double nearestEdge = 0.5 * Math.Min(width, height);
        double cornerRadius = 0.5 * Math.Sqrt(width * width + height * height);
        var layout = new StripPixel[config.Leds];
        int logicalStart = 0, sampleStart = 0;
        for (int side = 0; side < counts.Length; side++)
        {
            for (int local = 0; local < counts[side]; local++)
            {
                int logical = logicalStart + local;
                int output = reverse ? corner + config.Offset - 1 - logical : logical - corner - config.Offset;
                output = ((output % config.Leds) + config.Leds) % config.Leds;
                double along = (gap + local + 0.5) / (counts[side] + 2 * gap);
                double x, y;
                switch (side)
                {
                    case 0: x = along; y = 0; break;
                    case 1: x = 1; y = along; break;
                    case 2: x = 1 - along; y = 1; break;
                    default: x = 0; y = 1 - along; break;
                }
                double dx = (x - 0.5) * width;
                double dy = (y - 0.5) * height;
                double radius = Math.Sqrt(dx * dx + dy * dy);
                layout[output].RadialPosition = (radius - nearestEdge) / (cornerRadius - nearestEdge);
                layout[output].PerimeterPosition = (logical + 0.5) / config.Leds;
                layout[output].PictureSample = enabled[side] == false ? -1 :
                    sampleStart + (gap == 0 ? local * SideLengths[side] / counts[side] : (int)(along * SideLengths[side]));
            }
            logicalStart += counts[side];
            sampleStart += SideLengths[side];
        }
        return layout;
    }

    private static double MeanInstalledLength(int first, int opposite)
    {
        if (first == 0 || opposite == 0) return Math.Max(first, opposite);
        return (first + opposite) * 0.5;
    }

    // Feather just inside each band's outer radius. Outside it the mask is exactly zero.
    private static double BandCoverage(double front, double radialPosition)
    {
        double t = Math.Max(0, Math.Min(1, (front - radialPosition) / 0.10));
        return t * t * (3 - 2 * t);
    }

    private static void RenderReaction(byte[] pixels, StripPixel[] layout, double now, Tuning config, AudioAnalyzer.Frame audio, bool picture,
        double[] pictureGain = null, double[] gainFrom = null, double mix = 1)
    {
        if (picture && config.AudioBlend == 0)
        {
            for (int i = 0; i < layout.Length; i++) pictureGain[i] = 1;
            return; // The screen renderer already mapped the pixels and cleared disabled sides.
        }
        // Precompute position-independent values once per output frame.
        if (picture && config.AudioSampling != "impact")
        {
            // Frame is a value type. Only the picture renderer gets the extra contrast.
            double lift = 0.72 * audio.PictureAccent;
            // Beat flash can miss accents below the onset detector's trigger threshold.
            audio.Beat = Math.Max(audio.Beat, audio.PictureAccent * 0.85);
            audio.Level += (1 - audio.Level) * lift;
            audio.Ambient += (1 - audio.Ambient) * lift;
            audio.Bass += audio.Bass * (1 - audio.Bass) * lift;
            audio.Mid += audio.Mid * (1 - audio.Mid) * lift;
            audio.Treble += audio.Treble * (1 - audio.Treble) * lift;
        }
        double pulseFront = 0.10 + 1.02 * audio.Level;
        double beat = picture ? audio.Beat : Math.Sqrt(audio.Beat) * audio.Beat;
        double blend = config.AudioBlend / 100.0;
        double strength = blend * (1.5 - 0.5 * blend);
        bool intensityOnly = picture && config.AudioReaction == "intensity";
        // Follow accents more closely than the sustained bed.
        double brightness = intensityOnly ? 0.70 * audio.Level + 0.30 * (config.AudioSampling == "impact" ? audio.Beat : audio.PictureAccent) : 1;
        double bassFront = 1.12 * Math.Sqrt(audio.Bass);
        double midFront = 1.12 * Math.Sqrt(audio.Mid);
        double trebleFront = 1.12 * Math.Sqrt(audio.Treble);
        double activity = Math.Min(1, 10 * Math.Max(audio.Bass, Math.Max(audio.Mid, audio.Treble)));
        for (int i = 0; i < layout.Length; i++)
        {
            if (layout[i].PictureSample < 0)
            {
                Array.Clear(pixels, 3*i, 3);
                continue;
            }
            double radius = layout[i].RadialPosition;
            double amount, r, g, b;
            if (intensityOnly) { amount = brightness; r = g = b = 0; }
            else switch (config.AudioReaction)
            {
                case "pulse":
                    // Smooth the edge of a disk expanding from the center of the picture.
                    double cover = Math.Max(0, Math.Min(1, 0.5 + (pulseFront - radius) / 0.42));
                    amount = audio.Level * cover * cover * (3 - 2 * cover);
                    r = 42 * amount; g = 142 * amount; b = 172 * amount;
                    break;
                case "bass":
                    double wave = 0.5 + 0.5 * Math.Cos(4 * Math.PI * layout[i].PerimeterPosition - now / 650);
                    amount = audio.Bass * (0.20 + 0.80 * wave);
                    r = 24 * amount; g = 90 * amount; b = 145 * amount;
                    break;
                case "beat":
                    amount = beat;
                    r = 164 * amount; g = 196 * amount; b = 210 * amount;
                    break;
                case "ambient":
                    double glow = 0.5 + 0.5 * Math.Cos(2 * Math.PI * layout[i].PerimeterPosition - now / 2100);
                    amount = audio.Ambient * (0.12 + 0.88 * glow * glow);
                    r = 26 * amount; g = 112 * amount; b = 136 * amount;
                    break;
                default:
                    // Three concentric bands share the physical screen center.
                    double lowMask = BandCoverage(bassFront, radius);
                    double midMask = BandCoverage(midFront, radius);
                    double highMask = BandCoverage(trebleFront, radius);
                    amount = activity * Math.Max(lowMask, Math.Max(midMask, highMask));
                    double low = audio.Bass * lowMask;
                    double mid = audio.Mid * midMask;
                    double high = audio.Treble * highMask;
                    double scale = 1 / Math.Max(1, low + mid + high);
                    r = (55*low + 42*mid + 145*high) * scale;
                    g = (78*low + 148*mid + 177*high) * scale;
                    b = (126*low + 137*mid + 180*high) * scale;
                    break;
            }
            int j = 3*i;
            if (picture)
            {
                r = pixels[j]; g = pixels[j+1]; b = pixels[j+2];
                // At full blend, reveal only the area covered by the reaction.
                double gain = CombinedGain(amount, blend, strength);
                if (strength > 0 && mix < 1) gain = gainFrom[i] + (gain - gainFrom[i]) * mix;
                pictureGain[i] = gain;
                r *= gain; g *= gain; b *= gain;
            }
            pixels[j] = (byte)Math.Round(r);
            pixels[j+1] = (byte)Math.Round(g);
            pixels[j+2] = (byte)Math.Round(b);
        }
    }
    internal static double CombinedGain(double amount, double blend, double strength)
    {
        // At the upper end a moderate accent can reveal the full sampled color.
        // The soft knee preserves gradation below the peak and leaves silence dark.
        double x = Math.Min(1, amount / 0.55);
        double vivid = x * x * (3 - 2 * x);
        double response = amount + blend * blend * (vivid - amount);
        return 1 - strength * (1 - response);
    }
    // Nearest 8-bit PQ codes for 25, 50, 100, 203, 400 and 1000 nits.
    private static readonly byte[] HdrCodes=BuildHdrCodes();
    private static byte[] BuildHdrCodes()
    {
        var levels=new[]{25,50,100,203,400,1000};
        var codes=new byte[levels.Length];
        int code=0;
        for(int i=0;i<levels.Length;i++){
            while(code<255 && TizenAmbilight.VideoPlaneCapture.PqNits(code)+
                  TizenAmbilight.VideoPlaneCapture.PqNits(code+1)<2*levels[i])code++;
            codes[i]=(byte)code;
        }
        return codes;
    }
    private static byte[] HdrSteps(int reference)
    {
        var result=new byte[HdrCodes.Length];
        for(int i=0;i<result.Length;i++){
            byte r,g,b;
            TizenAmbilight.VideoPlaneCapture.YuvToRgb(HdrCodes[i],128,128,1,1,1,1,true,true,
                out r,out g,out b,reference);
            result[i]=g;
        }
        return result;
    }
    private static readonly byte[] GrayLevels={64,96,128,160,200,248};

    // Separate adjacent light pools on the wall, including the strip seam.
    private static byte GrayStep(int index,int count,byte[] levels=null)
    {
        int band=index*6/count;
        int start=(band*count+5)/6, end=((band+1)*count+5)/6;
        int gap=(end-start)/6;
        if(index-start<gap/2 || end-index<=gap-gap/2)return 0;
        return (levels??GrayLevels)[band];
    }

    private static void EdgeColor(byte[] rgb,int j,StripPixel pixel,Tuning config)
    {
        // Layout already accounts for physical direction, corner and offset.
        int logical=(int)(pixel.PerimeterPosition*config.Leds);
        int side=logical<config.TopCount?0:logical<config.TopCount+config.RightCount?1:
                 logical<config.Leds-config.LeftCount?2:3;
        if(side==0 || side==3)rgb[j]=160;
        if(side==1 || side==3)rgb[j+1]=160;
        if(side==2)rgb[j+2]=160;
    }

    private static byte[] ReadPattern(string path,Tuning config,StripPixel[] layout)
    {
        if(!File.Exists(path))return null;
        try{
            string[] parts=File.ReadAllText(path).Split(' ');
            long until, now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if((parts.Length!=7 && parts.Length!=8 && parts.Length!=15) || !long.TryParse(parts[0],out until) || until<=now || until>now+15000)return null;
            var v=new int[parts.Length-1];
            for(int i=0;i<v.Length;i++)if(!int.TryParse(parts[i+1],out v[i]) || v[i]<0)return null;
            if(v.Length==14){
                if(v[0]!=8 || v[6]>4096 || v[7]>4096 || v[8]>4096 || v[9]>4096 ||
                   v[10]>15 || v[11]>3 || v[12]>1 || v[13]>4095)return null;
                int total=v[6]+v[7]+v[8]+v[9];
                if(total<1 || total>4096)return null;
                // Only the temporary pattern uses this map. Capture keeps the saved layout.
                config=new Tuning {
                    Leds=total,TopCount=v[6],RightCount=v[7],BottomCount=v[8],LeftCount=v[9],
                    Top=(v[10]&1)!=0,Right=(v[10]&2)!=0,Bottom=(v[10]&4)!=0,Left=(v[10]&8)!=0,
                    StartCorner=new[]{"top-left","top-right","bottom-right","bottom-left"}[v[11]],
                    Direction=v[12]==1?"reverse":"normal",Offset=v[13],
                    Brightness=config.Brightness,Black=config.Black
                };
                layout=MapStrip(config);
            }
            else if(v[0]==7 ? (v.Length!=7 || v[6]<100 || v[6]>1000) : v.Length!=6)return null;
            if(v[0]<1 || v[0]>8 || v[1]>150 || v[2]>150 || v[3]>150 ||
               v[4]<50 || v[4]>250 || v[5]>200)return null;
            var test=new Tuning {Red=v[1],Green=v[2],Blue=v[3],Gamma=v[4],Saturation=v[5],
                                 Brightness=config.Brightness,Black=config.Black};
            test.BuildCurve();
            var levels=v[0]==7?HdrSteps(v[6]):GrayLevels;
            int enabled=0,index=0;
            foreach(var pixel in layout)if(pixel.PictureSample>=0)enabled++;
            var rgb=new byte[config.Leds*3];
            for(int i=0;i<config.Leds;i++){
                if(layout[i].PictureSample<0)continue;
                int j=i*3;
                if(v[0]==8){
                    EdgeColor(rgb,j,layout[i],config);
                }
                else if(v[0]<=3)rgb[j+v[0]-1]=160;
                else if(v[0]==6){
                    rgb[j]=160;rgb[j+1]=104;rgb[j+2]=72;
                }else rgb[j]=rgb[j+1]=rgb[j+2]=(byte)(v[0]==4?160:GrayStep(index++,enabled,levels));
            }
            // Primaries and edge markers must isolate channels even at zero picture saturation.
            if(v[0]<=3 || v[0]==8)test.ApplyAudio(rgb);else test.Apply(rgb);
            return rgb;
        }catch(IOException){return null;}
        catch(UnauthorizedAccessException){return null;}
    }

    private static int udpErrors;
    private static byte sequence = 1;

    private static void SendDdp(UdpClient udp, System.Net.IPEndPoint endpoint, byte[] rgb, Tuning config, byte[] preview)
    {
        const int ChannelsPerPacket = 1440;
        for (int offset = 0; offset < rgb.Length; offset += ChannelsPerPacket)
        {
            int count = Math.Min(ChannelsPerPacket, rgb.Length - offset);
            if (count <= 0) break;
            bool last = offset + count == rgb.Length;
            bool raw = config.Protocol=="dnrgb";
            int header = raw ? 4 : 10;
            var packet = new byte[header + count];
            if(raw) {
                packet[0]=4; packet[1]=2;
                packet[2]=(byte)((offset/3)>>8); packet[3]=(byte)(offset/3);
            } else {
            packet[0] = (byte)(last ? 0x41 : 0x40);
            packet[1] = sequence;
            sequence = (byte)(sequence % 15 + 1);
            packet[2] = 0x0B;
            packet[3] = 1;
            packet[4] = (byte)(offset >> 24);
            packet[5] = (byte)(offset >> 16);
            packet[6] = (byte)(offset >> 8);
            packet[7] = (byte)offset;
            packet[8] = (byte)(count >> 8);
            packet[9] = (byte)count;
            }
            Buffer.BlockCopy(rgb, offset, packet, header, count);
            udp.Send(packet, packet.Length, endpoint);
            if (preview != null) {
                for (int i = 0; i < preview.Length / 3; i++) {
                    int index = (i * rgb.Length / preview.Length) * 3 - offset;
                    if (index >= 0 && index < count) Buffer.BlockCopy(packet, header + index, preview, i * 3, 3);
                }
            }
        }
    }

}
