using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Speech.Synthesis;
using System.Text.Json;
using Kitecue.Audio;
using Kitecue.Core;

namespace Kitecue.App;

public partial class App
{
    // No desktop executor, cloud provider or physical microphone is instantiated by this check.
    private async Task<int> CheckContinuousVoiceAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        var scripts = new[] { "Can you hear me?", "What time is it?", "Stop.", "Open the calculator.", "Wait." };
        var samples = new List<float[]>();
        foreach (var phrase in scripts)
        {
            string path = Path.Combine(folder,Guid.NewGuid().ToString("N")+".wav");
            using(var synth = new SpeechSynthesizer())
            {
                synth.SetOutputToWaveFile(path);
                synth.Speak(phrase);
            }
            samples.Add(ReplayAudioSource.LoadWavAs16kMono(path));
            File.Delete(path);
        }
        var statuses = new ConcurrentQueue<(string State,long Ms)>();
        var heard = new ConcurrentQueue<(string Text,long Ms)>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = deadline.Token;
        var sw = Stopwatch.StartNew();
        var pipeline = new ContinuousVoiceSession();
        await using var replay = new ReplayAudioSource(new SystemClock());
        var loop = Task.Run(()=>pipeline.RunAsync(replay,new KitecueSettings(),s=>statuses.Enqueue((s,sw.ElapsedMilliseconds)),_=>{},
            s=>{heard.Enqueue((s,sw.ElapsedMilliseconds));return Task.CompletedTask;},ct));
        while (!replay.IsCapturing && !loop.IsCompleted) await Task.Delay(15,ct);
        if(loop.IsCompleted) await loop;
        var noise = new float[16000];
        var rng = new Random(121);
        for (int i=0;i<noise.Length;i++) noise[i]=(float)(rng.NextDouble()-.5)*.001f;
        replay.FeedSamples16kMono(noise,850);
        await Task.Delay(600,ct);
        bool silent = heard.IsEmpty;
        var rows=new List<object>();
        int correct = 0;
        for(int i=0;i<20;i++)
        {
            var pcm=samples[i%scripts.Length];
            var begin=sw.ElapsedMilliseconds;
            var expected=scripts[i%scripts.Length];
            var before=heard.Count;
            for (int j=0;j<pcm.Length;j+=512)
            {
                replay.FeedSamples16kMono(pcm.AsSpan(j,Math.Min(512,pcm.Length-j)),0);
                await Task.Delay(31,ct);
            }
            replay.FeedSamples16kMono([],1050);
            for(int j=0;j<200 && heard.Count==before && !loop.IsCompleted;j++) await Task.Delay(20,ct);
            if(loop.IsCompleted) await loop;
            var result=heard.Skip(before).FirstOrDefault();
            var onset=statuses.FirstOrDefault(s=>s.Ms>=begin && s.State=="Hearing you").Ms;
            var decode=statuses.FirstOrDefault(s=>s.Ms>=begin && s.State=="Transcribing").Ms;
            var equal = LocalIntentParser.Normalize(result.Text ?? "")==LocalIntentParser.Normalize(expected);
            if(equal)correct++;
            rows.Add(new{expected,actual=result.Text,equal,decodeMs=result.Ms-decode,onsetMs=onset-begin});
            await Task.Delay(90,ct);
        }
        bool active = replay.IsCapturing;
        replay.SimulateDeviceLoss("Fixture unplugged");
        bool lost=false;
        try{await loop.WaitAsync(TimeSpan.FromSeconds(4));} catch(IOException){lost=true;}
        int count=heard.Count;
        bool ok = silent && active && lost && !replay.IsCapturing && count==20 && correct==20;
        File.WriteAllText(Path.Combine(folder,"voice.json"),JsonSerializer.Serialize(new{ok,silent,active,lost,count,correct,rows},new JsonSerializerOptions{WriteIndented=true}));
        return ok?0:1;
    }
}
