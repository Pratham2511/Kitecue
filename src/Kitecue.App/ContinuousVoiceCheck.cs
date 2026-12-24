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
    private async Task<int> CheckPausesAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        float[] Clip(string text)
        {
            string wav = Path.Combine(folder,Guid.NewGuid().ToString("N")+".wav");
            try
            {
                using(var synth = new SpeechSynthesizer()) { synth.SetOutputToWaveFile(wav); synth.Speak(text); }
                var raw = ReplayAudioSource.LoadWavAs16kMono(wav);
                return raw[Array.FindIndex(raw,s=>Math.Abs(s)>0.003f)..(Array.FindLastIndex(raw,s=>Math.Abs(s)>0.003f)+1)];
            }
            finally { File.Delete(wav); }
        }
        var first=Clip("Open the calculator");
        var second=Clip("and then open the calendar.");
        var heard=new ConcurrentQueue<string>();
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct=deadline.Token;
        var pipeline=new ContinuousVoiceSession();
        await using var replay=new ReplayAudioSource(new SystemClock());
        var watch=Stopwatch.StartNew();
        long finalAt=0;
        var settings=new KitecueSettings { SelectedAsrModel="ggml-small.en-q5_1.bin" };
        var loop=Task.Run(()=>pipeline.RunAsync(replay,settings,s=>{if(s=="Transcribing")Interlocked.Exchange(ref finalAt,watch.ElapsedMilliseconds);},_=>{},
            s=>{heard.Enqueue(s);return Task.CompletedTask;},ct));
        var rows=new List<object>();
        bool ok=true;
        try
        {
            while(!replay.IsCapturing && !loop.IsCompleted) await Task.Delay(15,ct);
            if(loop.IsCompleted) await loop;
            foreach(var gap in new[]{350,750,1100})
            {
                int before=heard.Count;
                float[] pcm=[..new float[4800],..first,..new float[gap*16],..second,..new float[28000]];
                bool early=false;
                for(int j=0;j<pcm.Length;j+=512)
                {
                    replay.FeedSamples16kMono(pcm.AsSpan(j,Math.Min(512,pcm.Length-j)),0);
                    await Task.Delay(31,ct);
                    if(j<pcm.Length-28000 && heard.Count!=before) early=true;
                }
                await pipeline.WaitForSpeechAsync(ct);
                if(loop.IsCompleted) await loop;
                var parts=heard.Skip(before).ToArray();
                var text=string.Join(" ",parts).ToLowerInvariant();
                int i=text.IndexOf("calculator",StringComparison.Ordinal);
                bool pass=!early && parts.Length==1 && i>=0 && text.IndexOf("calendar",StringComparison.Ordinal)>i;
                rows.Add(new{gap,early,parts,pass,decodeWaitMs=watch.ElapsedMilliseconds-Interlocked.Read(ref finalAt)});
                ok &= pass;
            }
        }
        finally
        {
            await deadline.CancelAsync();
            try { await loop; } catch(OperationCanceledException) { }
        }
        File.WriteAllText(Path.Combine(folder,"pauses.json"), JsonSerializer.Serialize(new{ok,rows}));
        return ok?0:1;
    }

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
            replay.FeedSamples16kMono([],1700);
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
