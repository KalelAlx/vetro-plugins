using System;
using System.IO;
using System.Threading;
class Checks
{
    static void Require(bool value) { if (!value) throw new Exception("WLED helper regression"); }
    sealed class TestBinding : PlaybackBinding
    {
        public string Key = "original";
        public TestBinding() : base(null) {}
        internal override string Identity() { return Key; }
    }
    static void Identity(string root)
    {
        string card = Path.Combine(root,"card0");
        string file = Path.Combine(card,"pcm5c","info");
        Directory.CreateDirectory(Path.GetDirectoryName(file));
        File.WriteAllText(Path.Combine(card,"id"), "sdpaudio\n");
        string machine = Path.Combine(card,"device"), kernel = Path.Combine(root,"release");
        Directory.CreateDirectory(machine);
        File.WriteAllText(kernel,"5.4.77");
        File.WriteAllLines(Path.Combine(machine,"uevent"),new[]{"DRIVER=sdp-mc-audio","OF_COMPATIBLE_0=samsung,sdp-mc-audio","OF_FULLNAME=/sdp-mc-audio@00A00000"});
        for(int i=0;i<3;i++){
            string dump=Directory.CreateDirectory(Path.Combine(machine,"PCM DUMP"+i)).FullName;
            File.WriteAllText(Path.Combine(dump,"dapm_widget"),"");
            string pcm=Directory.CreateDirectory(Path.Combine(card,"pcmC0D"+(5+i)+"c")).FullName;
            File.WriteAllText(Path.Combine(pcm,"uevent"),"");
        }
        Require(TvAudioCapture.SdpDumpLayout(card,kernel));
        File.WriteAllText(kernel,"different");
        Require(!TvAudioCapture.SdpDumpLayout(card,kernel));
        File.WriteAllText(kernel,"5.4.77");
        Directory.CreateDirectory(Path.Combine(card,"pcmC0D8c"));
        Require(!TvAudioCapture.SdpDumpLayout(card,kernel));
        File.Delete(Path.Combine(machine,"PCM DUMP0","dapm_widget"));
        Require(!TvAudioCapture.SdpDumpLayout(card,kernel));
        string header = "card: 0\ndevice: 5\nstream: CAPTURE\n";
        foreach (var label in new[] { "id: 5\nname: ", "id: mic0 cap\nname: microphone",
            "id: pcm dump0 pcmdump0 codec-5\nname: microphone" })
        {
            File.WriteAllText(file, header + label);
            Require(TvAudioCapture.PlaybackDevice(root) == null);
        }
        File.WriteAllText(file,header + "id: pcm dump0 pcmdump0 codec-5\nname: ");
        Require(TvAudioCapture.PlaybackDevice(root) == "hw:0,5");
        var binding = new TestBinding();
        Require(TvAudioCapture.PlaybackDevice(root,binding) == "hw:0,5");
        File.WriteAllText(file,header + "id: 5\nname: ");
        Require(TvAudioCapture.PlaybackDevice(root,binding) == "hw:0,5");
        File.WriteAllText(file,header + "id: 5\nname: microphone");
        Require(TvAudioCapture.PlaybackDevice(root,binding) == null);
        File.WriteAllText(file,header + "id: 5\nname: ");
        binding.Key = "replacement";
        Require(TvAudioCapture.PlaybackDevice(root,binding) == null);
        File.Delete(file);
        file = Path.Combine(card,"pcm6c","info");
        Directory.CreateDirectory(Path.GetDirectoryName(file));
        File.WriteAllText(file,header.Replace("device: 5","device: 6")+"id: pcm dump1 pcmdump1 codec-6\nname: ");
        Require(TvAudioCapture.PlaybackDevice(root) == "hw:0,6");
        File.WriteAllText(Path.Combine(card,"id"),"USBMic");
        Require(TvAudioCapture.PlaybackDevice(root) == null);
    }
    static unsafe void PictureBorders()
    {
        const int w=320,h=180,stride=352;
        var border=new WledAmbiPpi.PictureBorder();
        var image=new byte[stride*h];
        fixed(byte* buf=image)
        {
            void Frame(int top,int bottom,int left,int right,byte black)
            {
                for(int y=0;y<h;y++) for(int x=0;x<w;x++)
                    image[y*stride+x]=y<top || y>=h-bottom || x<left || x>=w-right?black:(byte)100;
            }
            Frame(22,24,0,0,16);
            for(int i=0;i<2;i++)border.Scan(buf,stride,h,w,true);
            Require(border.Inset==0);
            border.Scan(buf,stride,h,w,true);
            Require(border.Inset==24);
            Frame(h,0,0,0,16);
            for(int i=0;i<5;i++)border.Scan(buf,stride,h,w,true);
            Require(border.Inset==24);
            Frame(0,0,0,0,16);
            for(int i=0;i<3;i++)border.Scan(buf,stride,h,w,true);
            Require(border.Inset==0);
            Frame(10,30,0,0,16);
            for(int i=0;i<5;i++)border.Scan(buf,stride,h,w,true);
            Require(border.Inset==0);
            Frame(0,0,35,38,28);
            for(int i=0;i<3;i++)border.Scan(buf,stride,w,h,false);
            Require(border.Inset==38);
        }
    }
    static void HybridChecks()
    {
        var plane=new byte[538*3];
        var output=new byte[plane.Length];
        var rgb=new int[12];
        var anchor=new int[12];
        Array.Fill(plane,(byte)100);
        rgb[0]=11;
        Require(!WledAmbiPpi.Fuse(plane,anchor,rgb,output,"average"));
        rgb[0]=64;
        Require(WledAmbiPpi.Fuse(plane,anchor,rgb,output,"average"));
        Require(output[85*3]>100 && output[0]==100 && output[172*3]==100);
        Require(!WledAmbiPpi.Fuse(plane,anchor,rgb,output,"side"));
        rgb[3]=64;
        int corner=100;
        for(int d=0;d<=255;d++)
        {
            rgb[6]=d;
            WledAmbiPpi.Fuse(plane,anchor,rgb,output,"average");
            Require(Math.Abs(output[0]-corner)<=1 && output[0]<=116);
            if(d<=12 || d>=120)Require(output[0]==100);
            corner=output[0];
        }
        Array.Fill(rgb,64);
        Require(WledAmbiPpi.Fuse(plane,anchor,rgb,output,"side") && output[0]==output[537*3]);
        Array.Fill(rgb,255);
        Require(!WledAmbiPpi.Fuse(plane,anchor,rgb,output,"average") && output[0]==100);
        Require(!WledAmbiPpi.Fuse(plane,rgb,anchor,output,"average") && output[0]==100);
        Require(!WledAmbiPpi.MajorTransition(plane,output));
        Array.Fill(output,(byte)0);
        Require(WledAmbiPpi.MajorTransition(plane,output) && WledAmbiPpi.MajorTransition(output,plane));
        Require(!WledAmbiPpi.Fuse(plane,rgb,rgb,output,"average"));
        Console.WriteLine("PASS Hybrid noise, locality, agreement, bounds and reset");
    }
    static void SamplerBackoffAndInterpolation()
    {
        foreach (int n in new[] { 4, 8, 16 })
        {
            var clockwise = WledAmbiPpi.SamplerOrder(n, false);
            for (int i = 0; i < n; i++) Require(clockwise[i] == i);
            var edges = new int[n*3];
            Require(WledAmbiPpi.EdgePeak(edges,n,true) == 0);
            edges[0] = 19;
            edges[n*3-1] = 20;
            Require(WledAmbiPpi.EdgePeak(edges,n,true) == 19);
            Require(WledAmbiPpi.EdgePeak(edges,n,false) == 20);
            edges[n*3/2+1] = 20;
            Require(WledAmbiPpi.EdgePeak(edges,n,true) == 20);
            var order = WledAmbiPpi.SamplerOrder(n);
            var seen = new bool[n];
            Require(order.Length == n);
            for (int i = 0; i < n; i++)
            {
                Require(!seen[order[i]]);
                seen[order[i]] = true;
                if (i % 2 == 1) Require(order[i] == order[i-1] + n/2);
            }
            int top = n == 16 ? 5 : n/4;
            Require(order[0] < top && order[2] >= top && order[2] < n/2);
            if (n == 8) Require(order[4] < top && order[6] >= top && order[6] < n/2);
        }
        int[] rgb = { 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255, 255, 255, 255 };
        int[] spots = { 2, 1, 1, 1 };
        var blocks = WledAmbiPpi.MapRegions(rgb, spots, false);
        var blend = WledAmbiPpi.MapRegions(rgb, spots, true);
        var reuse = new byte[blend.Length];
        Require(Object.ReferenceEquals(reuse,WledAmbiPpi.MapRegions(rgb,spots,true,reuse)));
        for(int j=0;j<reuse.Length;j++) Require(reuse[j]==blend[j]);
        Require(blocks[85*3] == 0 && blocks[86*3] == 255);
        Require(blend[85*3] > 0 && blend[86*3] < 255);
        Require(blend[171*3] == 255 && blend[172*3] == 0 && blend[172*3+1] == 255);
        Require(WledAmbiPpi.NativeRetryDelay(2, true) == 0);
        Require(WledAmbiPpi.NativeRetryDelay(3, true) == 5000);
        Require(WledAmbiPpi.NativeRetryDelay(4, true) == 10000);
        Require(WledAmbiPpi.NativeRetryDelay(10, true) == 20000);
        Require(WledAmbiPpi.NativeRetryDelay(10, false) == 500);
        Console.WriteLine("PASS sampler retry backoff and edge interpolation");
    }

    static void SamplerCompatibility()
    {
        foreach (string family in new[] { "ppi_ve", "ve", "cs_ve" })
        {
            var symbols = new System.Collections.Generic.Dictionary<string, IntPtr> {
                [family + "_get_rgb_measure_condition"] = new IntPtr(1),
                [family + "_set_rgb_measure_position"] = new IntPtr(2),
                [family + "_get_rgb_measure_pixel"] = new IntPtr(3)
            };
            var api = WledAmbiPpi.ResolveSampler(name => symbols.TryGetValue(name, out var ptr) ? ptr : IntPtr.Zero);
            Require(api.Family == family && api.Error == null);
            Require(api.Condition == new IntPtr(1) && api.Position == new IntPtr(2) && api.Pixel == new IntPtr(3));
        }
        Require(WledAmbiPpi.ResolveSampler(name => new IntPtr(1)).Family == "ppi_ve");
        var partial = WledAmbiPpi.ResolveSampler(name =>
            name == "ppi_ve_get_rgb_measure_pixel" ? IntPtr.Zero : new IntPtr(1));
        Require(partial.Family == "ve");
        var mixed = WledAmbiPpi.ResolveSampler(name =>
            name == "ppi_ve_get_rgb_measure_condition" || name == "ve_set_rgb_measure_position" ||
            name == "cs_ve_get_rgb_measure_pixel" ? new IntPtr(1) : IntPtr.Zero);
        Require(mixed.Family == null && mixed.Error.Contains("ppi_ve_set_rgb_measure_position"));
        Require(mixed.Condition == IntPtr.Zero && mixed.Position == IntPtr.Zero && mixed.Pixel == IntPtr.Zero);
        Require(!WledAmbiPpi.UseSampler(false, false, true, 2));
        Require(WledAmbiPpi.UseSampler(false, false, true, 3));
        Require(WledAmbiPpi.UseSampler(false, false, true, 15));
        Require(!WledAmbiPpi.UseSampler(false, true, true, 3));
        Require(WledAmbiPpi.UseSampler(true, true, true, 0));
        Require(WledAmbiPpi.UseSampler(false, false, false, 0));
        Console.WriteLine("PASS sampler family selection, partial APIs and picture fallback");
    }

    static void PrimaryChecks(string tmp)
    {
        var method=typeof(WledAmbiPpi).GetMethod("ReadPattern",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static);
        var map=typeof(WledAmbiPpi).GetMethod("MapStrip",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static);
        var config=new Tuning {Leds=4,TopCount=1,BottomCount=1,LeftCount=1,RightCount=1,Brightness=100};
        var layout=map.Invoke(null,new object[]{config});
        string path=System.IO.Path.Combine(tmp,"calibration");
        foreach(int saturation in new[]{0,10,100,200})
        for(int step=1;step<=3;step++){
            System.IO.File.WriteAllText(path,(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()+10000)+" "+step+" 100 100 100 100 "+saturation);
            var rgb=(byte[])method.Invoke(null,new object[]{path,config,layout});
            Require(rgb.Length==12);
            for(int i=0;i<rgb.Length;i++)Require(rgb[i]==(i%3==step-1?160:0));
        }
        System.IO.File.WriteAllText(path,(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()+10000)+" 8 100 100 100 100 100 2 1 1 1 13 0 0 0");
        var draft=(byte[])method.Invoke(null,new object[]{path,config,layout});
        Require(draft.Length==15 && draft[0]==160 && draft[3]==160 && draft[7]==0 &&
                draft[11]==160 && draft[12]==160 && draft[13]==160);
        Require(config.Leds==4 && config.TopCount==1);
        Console.WriteLine("PASS temporary strip mapping and disabled edges");
        Console.WriteLine("PASS isolated RGB tests independent of saturation");
    }
    static void OutputChecks()
    {
        var entry=typeof(WledAmbiPpi).GetMethod("Main",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static);
        Require((int)entry.Invoke(null,new object[]{new[]{"--check-output"}})==0);
    }
    static void Ownership()
    {
        ManualResetEventSlim inside=new ManualResetEventSlim(), finish=new ManualResetEventSlim(), released=new ManualResetEventSlim();
        int starts=0, releases=0, captureThread=0;
        var worker=new PictureWorker(wanted => {
            captureThread=Thread.CurrentThread.ManagedThreadId;
            Interlocked.Increment(ref starts);inside.Set();finish.Wait();
            // Even a rapid off/on cannot cancel the previous owner's stop.
            if(starts==1)Require(!wanted());
        }, () => {
            Require(captureThread==Thread.CurrentThread.ManagedThreadId);
            Interlocked.Increment(ref releases);released.Set();
        });
        worker.Update(true);Require(inside.Wait(2000));
        worker.Update(false);worker.Update(true);
        Require(starts==1 && releases==0);
        finish.Set();Require(released.Wait(2000));
        Require(SpinWait.SpinUntil(()=>{worker.Update(true);return Volatile.Read(ref starts)>=2;},2000));
        worker.Shutdown();
        Require(starts==2 && releases==2);
        worker.Update(true);
        Require(starts==2);
        inside.Reset();finish.Reset();released.Reset();
        var blocked=new PictureWorker(wanted=>{inside.Set();finish.Wait();Require(!wanted());},()=>released.Set());
        blocked.Update(true);Require(inside.Wait(2000));
        var drain=new Thread(blocked.Shutdown);
        drain.Start();
        Require(!drain.Join(50) && !released.IsSet);
        finish.Set();Require(drain.Join(2000) && released.IsSet);
        blocked.Shutdown();
    }
    static void CombinedDynamics()
    {
        Require(WledAmbiPpi.CombinedGain(0, 0, 0) == 1 && WledAmbiPpi.CombinedGain(1, 0, 0) == 1);
        Require(WledAmbiPpi.CombinedGain(0, 1, 1) == 0 && WledAmbiPpi.CombinedGain(0.55, 1, 1) == 1);
        Require(WledAmbiPpi.CombinedGain(0.4, 1, 1) > 0.8);
        var analyzer = new AudioAnalyzer();
        var config = new Tuning {AudioSensitivity=100, AudioResponse=160, AudioSampling="music"};
        var block = new byte[AudioAnalyzer.BlockBytes];
        double low=1, high=0;
        for (int n=0;n<1000;n++)
        {
            // Steady master with a modest bass accent every half second, then silence and one isolated hit.
            double amplitude=n<700 ? (n%50<12 ? 0.16 : 0.12) : n==990 ? 0.40 : 0;
            for(int i=0;i<AudioAnalyzer.Frames;i++)
            {
                short v=(short)(32767*amplitude*Math.Sin(2*Math.PI*100*i/48000));
                int k=i*4; block[k]=block[k+2]=(byte)v; block[k+1]=block[k+3]=(byte)(v>>8);
            }
            var frame=analyzer.Analyze(block, config);
            if(n>=500 && n<700){low=Math.Min(low,frame.PictureAccent);high=Math.Max(high,frame.PictureAccent);}
            if(n>=980)Require(frame.PictureAccent<0.05);
        }
        Require(high-low>0.15);
        Console.WriteLine("Combined music accent range {0:F2} to {1:F2}", low,high);
    }
    static void TuningAndRuntimeSafety(string root)
    {
        // Minimal JSON with only IsRequired fields must preserve controls.json defaults via [OnDeserializing].
        string minJson = "{\"Hdr\":\"auto\",\"Saturation\":100,\"Brightness\":100,\"Gamma\":100,\"Reference\":203,\"Black\":0,\"Red\":100,\"Green\":100,\"Blue\":100,\"Smooth\":125,\"CaptureHz\":60,\"SendHz\":62,\"Source\":\"auto\",\"Fallback\":16,\"Bars\":\"both\",\"Depth\":16,\"SampleMode\":\"average\",\"Offset\":0,\"Direction\":\"normal\",\"Wled\":\"192.168.2.10\",\"Leds\":538,\"Zones\":512,\"ZonesMode\":\"match\",\"StartCorner\":\"bottom-left\"}";
        string cfgPath = Path.Combine(root, "tuning.json");
        File.WriteAllText(cfgPath, minJson);
        var fallback = new Tuning();
        var loaded = Tuning.ReadFrom(cfgPath, fallback);
        Require(loaded != fallback);
        Require(loaded.InterleaveSampler != false);
        File.WriteAllText(cfgPath, minJson.Insert(1, "\"InterleaveSampler\":false,"));
        Require(Tuning.ReadFrom(cfgPath, fallback).InterleaveSampler == false);
        Require(loaded.SamplerDelay(20) == 20);
        Require(new Tuning {SamplerSpeed="stable"}.SamplerDelay(20)==33);
        Require(new Tuning {SamplerSpeed="stable"}.SamplerDelay(40)==40);
        var v=new WledAmbiPpi.SlotValidator();
        Require(WledAmbiPpi.SlotValidator.Suspicious(1,70));
        Require(!WledAmbiPpi.SlotValidator.Suspicious(1,1));
        Require(WledAmbiPpi.SlotValidator.Suspicious(45,80));
        v.Observe(true,true);Require(v.Delay==16);
        v.Observe(true,true);Require(v.Delay==33 && v.Rejected==2);
        for(int j=0;j<127;j++)v.Observe(false,false);
        Require(v.Delay==33);
        v.Observe(false,false);Require(v.Delay==16);
        v.Reset();Require(v.Rejected==0 && v.Rechecks==0);
        Require(new Tuning { SamplerSpeed = "fast" }.SamplerDelay(20) == 16);
        Require(new Tuning { SamplerSpeed = "experimental" }.SamplerDelay(20) == 12);
        Require(new Tuning { SamplerSpeed = "fast" }.SamplerDelay(10) == 10);
        Require(new Tuning { SamplerSpeed = "unknown" }.SamplerDelay(30) == 30);
        Require(loaded.AudioBlend == 35);
        Require(loaded.AudioSensitivity == 100);
        Require(loaded.Protocol == "ddp");
        Require(loaded.HasTarget);

        File.WriteAllText(cfgPath, minJson.Replace("\"Brightness\":100", "\"Brightness\":50"));
        var dimmed = Tuning.ReadFrom(cfgPath, loaded);
        byte[] picture = {200, 100, 50}, audio = {200, 100, 50};
        dimmed.Apply(picture);
        dimmed.ApplyAudio(audio);
        Require(picture[0] == 100 && picture[1] == 50 && picture[2] == 25);
        Require(audio[0] == 100 && audio[1] == 50 && audio[2] == 25);

        // Out-of-range Depth, negative Smooth, and malformed/non-private Wled must be rejected or marked non-target.
        File.WriteAllText(cfgPath, minJson.Replace("\"Depth\":16", "\"Depth\":500"));
        Require(Tuning.ReadFrom(cfgPath, loaded) == loaded);
        File.WriteAllText(cfgPath, minJson.Replace("\"Smooth\":125", "\"Smooth\":-5"));
        Require(Tuning.ReadFrom(cfgPath, loaded) == loaded);
        File.WriteAllText(cfgPath, minJson.Replace("192.168.2.10", "not-an-ip"));
        Require(Tuning.ReadFrom(cfgPath, loaded) == loaded);
        File.WriteAllText(cfgPath, minJson.Replace("192.168.2.10", "192.0.2.10"));
        Require(!Tuning.ReadFrom(cfgPath, loaded).HasTarget);
        Require(!Tuning.IsPrivateTarget("0.0.0.0"));
        Require(!Tuning.IsPrivateTarget("127.0.0.1"));
        Require(!Tuning.IsPrivateTarget("169.254.1.1"));
        Require(!Tuning.IsPrivateTarget("224.0.0.1"));
        Require(!Tuning.IsPrivateTarget("255.255.255.255"));
        Require(!Tuning.IsPrivateTarget("172.32.0.1"));
        Require(!Tuning.IsPrivateTarget("192.168.1.01"));
        Require(Tuning.IsPrivateTarget("192.168.1.50"));
        Require(Tuning.IsPrivateTarget("10.3.1.13"));
        Require(Tuning.IsPrivateTarget("172.31.2.1"));

        // WriteRuntimeFile writes atomically and refuses symlink targets and symlink directories.
        string runtime = Path.Combine(root, "rt");
        Directory.CreateDirectory(runtime);
        Require(WledAmbiPpi.WriteRuntimeFile(runtime, "rate.txt", "ok"));
        Require(File.ReadAllText(Path.Combine(runtime, "rate.txt")) == "ok");
        string victim = Path.Combine(root, "victim.txt");
        File.WriteAllText(victim, "untouched");
        string symFile = Path.Combine(runtime, "preview.b64");
        File.CreateSymbolicLink(symFile, victim);
        Require(!WledAmbiPpi.WriteRuntimeFile(runtime, "preview.b64", "overwritten"));
        Require(File.ReadAllText(victim) == "untouched");
        string symDir = Path.Combine(root, "rt-link");
        Directory.CreateSymbolicLink(symDir, runtime);
        Require(!WledAmbiPpi.WriteRuntimeFile(symDir, "rate.txt", "bad"));
        Require(File.ReadAllText(Path.Combine(runtime, "rate.txt")) == "ok");

        string heartbeat = Path.Combine(runtime, "capture-heartbeat");
        DateTime now = DateTime.UtcNow;
        Require(!WledAmbiPpi.HasCaptureHeartbeat(runtime, now));
        File.WriteAllText(heartbeat, "");
        File.SetLastWriteTimeUtc(heartbeat, now.AddSeconds(-2));
        Require(WledAmbiPpi.HasCaptureHeartbeat(runtime, now));
        Require(!WledAmbiPpi.HasCaptureHeartbeat(symDir, now));
        Require(!WledAmbiPpi.HasCaptureHeartbeat(runtime, now.AddSeconds(7)));
        long second = System.Diagnostics.Stopwatch.Frequency;
        Require(WledAmbiPpi.HasCaptureHeartbeat(runtime, now.AddMinutes(-1), second));
        Require(!WledAmbiPpi.HasCaptureHeartbeat(runtime, now.AddMinutes(-1).AddSeconds(9), 10 * second));
        File.SetLastWriteTimeUtc(heartbeat, now.AddMinutes(-1).AddSeconds(9));
        Require(WledAmbiPpi.HasCaptureHeartbeat(runtime, now.AddMinutes(-1).AddSeconds(9), 10 * second));
        File.Delete(heartbeat);
        File.CreateSymbolicLink(heartbeat, victim);
        Require(!WledAmbiPpi.HasCaptureHeartbeat(runtime, now.AddSeconds(1)));
    }
    static void Main()
    {
        string tmp=Directory.CreateTempSubdirectory().FullName;
        try {PictureBorders();HybridChecks();SamplerBackoffAndInterpolation();SamplerCompatibility();OutputChecks();PrimaryChecks(tmp);CombinedDynamics();Identity(tmp);Ownership();TuningAndRuntimeSafety(tmp);Console.WriteLine("PASS device identity, tuning safety, and single-owner capture lifecycle");}
        finally {Directory.Delete(tmp,true);}
    }
}
