using System;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

[DataContract]
internal sealed class Tuning
{
    [DataMember(IsRequired=true)] public string Hdr = "auto";
    [DataMember(IsRequired=true)] public int Saturation = 100;
    [DataMember(IsRequired=true)] public int Brightness = 100;
    [DataMember(IsRequired=true)] public int Gamma = 100;
    [DataMember(IsRequired=true)] public int Reference = 203;
    [DataMember(IsRequired=true)] public int Black = 0;
    [DataMember(IsRequired=true)] public int Red = 100;
    [DataMember(IsRequired=true)] public int Green = 100;
    [DataMember(IsRequired=true)] public int Blue = 100;
    [DataMember] public int Blend;
    [DataMember] public int Glow;
    [DataMember(IsRequired=true)] public int Smooth = 125;
    [DataMember(IsRequired=true)] public int SendHz = 62;
    [DataMember(IsRequired=true)] public string Source = "auto";
    [DataMember] public string SamplerSpeed = "compatible";
    internal int SamplerDelay(int reported)
    {
        if (SamplerSpeed == "stable" || SamplerSpeed == "adaptive") return Math.Max(33,reported);
        if (SamplerSpeed == "fast") return Math.Min(reported, 16);
        if (SamplerSpeed == "experimental") return Math.Min(reported, 12);
        return reported;
    }
    [DataMember] public bool? InterleaveSampler;
    [DataMember] public bool InterpolateSampler;
    [DataMember(IsRequired=true)] public int Fallback = 16;
    [DataMember(IsRequired=true)] public string Bars = "both";
    [DataMember(IsRequired=true)] public int Depth = 16;
    [DataMember(IsRequired=true)] public string SampleMode = "average";
    [DataMember(IsRequired=true)] public int Offset = 0;
    [DataMember] public int CornerGap = 0;
    [DataMember(IsRequired=true)] public string Direction = "normal";
    [DataMember(IsRequired=true)] public string Wled = "127.0.0.1";
    [DataMember(IsRequired=true)] public int Leds = 538;
    [DataMember(IsRequired=true)] public int Zones = 512;
    [DataMember(IsRequired=true)] public string ZonesMode = "match";
    [DataMember] public bool Sync = true;
    [DataMember] public string Lighting = "screen";
    [DataMember] public bool ImmediatePicture;
    [DataMember] public string Protocol = "ddp";
    [DataMember] public string ImpactEffect, BalancedEffect, MusicEffect, CustomDetector;
    [DataMember] public int CustomThreshold;
    public double AccentThreshold = 0.29;
    [DataMember] public string PictureImpactEffect, PictureBalancedEffect, PictureMusicEffect, PictureAudioReaction;
    [DataMember] public string AudioReaction = "spectrum";
    [DataMember] public int AudioSensitivity = 100;
    [DataMember] public int AudioBlend = 35;
    [DataMember] public string AudioSampling = "balanced";
    [DataMember] public int AudioResponse = 160;
    [DataMember] public bool? Top;
    [DataMember] public bool? Right;
    [DataMember] public bool? Bottom;
    [DataMember] public bool? Left;
    [DataMember] public int TopCount = 172;
    [DataMember] public int RightCount = 97;
    [DataMember] public int BottomCount = 172;
    [DataMember] public int LeftCount = 97;
    public static bool IsPrivateTarget(string address)
    {
        System.Net.IPAddress ip;
        if (string.IsNullOrEmpty(address) || !System.Net.IPAddress.TryParse(address, out ip)) return false;
        if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || ip.ToString() != address) return false;
        byte[] b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
    }
    public bool HasTarget { get { return IsPrivateTarget(Wled); } }
    public int EffectiveZones { get { return ZonesMode=="match" ? Math.Min(538,Leds) : Zones; } }
    [DataMember(IsRequired=true)] public string StartCorner = "bottom-left";
    private double[] curve;
    private static readonly object ReadSync = new object();
    private static string lastJson;
    private static Tuning lastTuning;
    private static readonly string ConfigFile = Path.Combine(Path.GetDirectoryName(typeof(Tuning).Assembly.Location),"config.json");

    [OnDeserializing]
    private void OnDeserializing(StreamingContext context)
    {
        Sync = true;
        Lighting = "screen";
        Protocol = "ddp";
        CustomThreshold = 29;
        AccentThreshold = 0.29;
        AudioReaction = "spectrum";
        AudioSensitivity = 100;
        AudioBlend = 35;
        AudioSampling = "balanced";
        AudioResponse = 160;
        TopCount = 172;
        RightCount = 97;
        BottomCount = 172;
        LeftCount = 97;
    }

    public static Tuning Read(Tuning previous)
    {
        return ReadFrom(ConfigFile, previous);
    }

    internal static Tuning ReadFrom(string path, Tuning previous)
    {
        lock (ReadSync)
        {
            try {
                string json=File.ReadAllText(path);
                if (path==ConfigFile && json==lastJson) return lastTuning ?? previous;
                using(var stream=new MemoryStream(Encoding.UTF8.GetBytes(json))) {
                    var serializer=new DataContractJsonSerializer(typeof(Tuning));
                    var t=(Tuning)serializer.ReadObject(stream);
                    System.Net.IPAddress parsedIp;
                    if (t.SendHz<5 || t.SendHz>62 || t.Depth<0 || t.Depth>48 ||
                        t.Blend<0 || t.Blend>100 || t.Glow<0 || t.Glow>100 ||
                        t.Smooth<0 || t.Smooth>3000 || t.Gamma<50 || t.Gamma>250 ||
                        t.Brightness<0 || t.Brightness>100 || t.Saturation<0 || t.Saturation>200 ||
                        t.Reference<100 || t.Reference>1000 || t.Black<0 || t.Black>40 ||
                        t.Red<0 || t.Red>150 || t.Green<0 || t.Green>150 || t.Blue<0 || t.Blue>150 ||
                        t.CornerGap<0 || t.CornerGap>100 || t.Offset<0 || t.Offset>4095 || t.Leds<1 || t.Leds>4096 || t.Zones<4 || t.Zones>512 ||
                        (t.ZonesMode!="match" && t.ZonesMode!="custom") ||
                        string.IsNullOrEmpty(t.Wled) ||
                        !System.Net.IPAddress.TryParse(t.Wled, out parsedIp) ||
                        parsedIp.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                        return path==ConfigFile ? (lastTuning ?? previous) : previous;
                    if (t.TopCount < 0 || t.RightCount < 0 || t.BottomCount < 0 || t.LeftCount < 0 ||
                        Math.Max(Math.Max(t.TopCount, t.RightCount), Math.Max(t.BottomCount, t.LeftCount)) > t.Leds)
                        return path==ConfigFile ? (lastTuning ?? previous) : previous;
                    if (t.TopCount+t.RightCount+t.BottomCount+t.LeftCount != t.Leds)
                        return path==ConfigFile ? (lastTuning ?? previous) : previous;
                    if (String.IsNullOrEmpty(t.Lighting)) t.Lighting="screen";
                    if (String.IsNullOrEmpty(t.Protocol)) t.Protocol="ddp";
                    if (String.IsNullOrEmpty(t.AudioReaction)) t.AudioReaction="spectrum";
                    t.AudioSensitivity=Math.Max(25,Math.Min(300,t.AudioSensitivity));
                    t.AudioBlend=Math.Max(0,Math.Min(100,t.AudioBlend));
                    t.AudioResponse=Math.Max(40,Math.Min(600,t.AudioResponse==0?160:t.AudioResponse));
                    string pictureEffect=t.AudioSampling=="custom"?t.PictureAudioReaction:
                        t.AudioSampling=="impact"?t.PictureImpactEffect:t.AudioSampling=="music"?t.PictureMusicEffect:t.PictureBalancedEffect;
                    if (t.AudioSampling=="custom") {
                        t.AudioSampling=t.CustomDetector;
                        t.AccentThreshold=Math.Max(10,Math.Min(90,t.CustomThreshold))/100.0;
                    } else {
                        bool impact=t.AudioSampling=="impact", music=t.AudioSampling=="music";
                        t.AudioReaction=(impact?t.ImpactEffect:music?t.MusicEffect:t.BalancedEffect) ?? t.AudioReaction;
                        t.AudioSensitivity=100;
                        t.AudioResponse=impact?115:music?145:190;
                        t.AccentThreshold=impact?0.52:music?0.22:0.32;
                    }
                    if (t.Lighting=="screen-audio") t.AudioReaction=pictureEffect ?? "intensity";
                    if (t.AudioSampling!="impact" && t.AudioSampling!="music") t.AudioSampling="balanced";
                    t.BuildCurve();
                    if (path==ConfigFile) { lastJson=json; lastTuning=t; }
                    return t;
                }
            } catch(IOException) { return path==ConfigFile ? (lastTuning ?? previous) : previous; }
              catch(SerializationException) { return path==ConfigFile ? (lastTuning ?? previous) : previous; }
        }
    }
    public void BuildCurve()
    {
        curve=new double[256];
        for(int i=0;i<256;i++) curve[i]=255*Math.Pow(i/255.0,Gamma/100.0)*Brightness/10000.0;
    }
    public void Apply(byte[] rgb) { Correct(rgb, Saturation); }
    public void ApplyAudio(byte[] rgb) { Correct(rgb, 100); }

    private void Correct(byte[] rgb, int saturation)
    {
        if(curve==null || (Black==0 && Brightness==100 && Gamma==100 && Red==100 && Green==100 && Blue==100 && saturation==100))return;
        for(int i=0;i<rgb.Length;i+=3){
            int r=rgb[i],g=rgb[i+1],b=rgb[i+2];
            int hi=Math.Max(r,Math.Max(g,b));
            if(hi<=Black){rgb[i]=rgb[i+1]=rgb[i+2]=0;continue;}
            if(saturation!=100){
                double y=(54*r+183*g+19*b)/256.0;
                double amount=saturation/100.0;
                if(amount>1){
                    // Limit the chroma vector as a whole, keeping its hue and luminance.
                    int lo=Math.Min(r,Math.Min(g,b));
                    if(hi>y)amount=Math.Min(amount,(255-y)/(hi-y));
                    if(lo<y)amount=Math.Min(amount,y/(y-lo));
                }
                r=(int)Math.Round(y+(r-y)*amount);
                g=(int)Math.Round(y+(g-y)*amount);
                b=(int)Math.Round(y+(b-y)*amount);
            }
            double rr=curve[r]*Red, gg=curve[g]*Green, bb=curve[b]*Blue;
            double peak=Math.Max(rr,Math.Max(gg,bb));
            // A common shoulder avoids flat-topping one channel when gain exceeds unity.
            double scale=peak>220 && (Red>100 || Green>100 || Blue>100)
                ? (255-1225/(peak-185))/peak : 1;
            rgb[i]=(byte)Math.Round(rr*scale);
            rgb[i+1]=(byte)Math.Round(gg*scale);
            rgb[i+2]=(byte)Math.Round(bb*scale);
        }
    }
}
