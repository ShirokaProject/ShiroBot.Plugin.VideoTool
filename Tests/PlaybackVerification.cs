using System.Globalization;
using System.Text.Json;
using ShiroBot.Plugin.VideoTool;

internal static class PlaybackVerification
{
    internal static async Task RunAsync(string root, string ffmpeg, string gifsicle, CancellationToken token)
    {
        var directory = Path.Combine(root, "playback operations");
        Directory.CreateDirectory(directory);
        var config = new PluginConfig { FfmpegPath = ffmpeg, GifsiclePath = gifsicle, VideoMaxHeight = 128, VideoMaxFps = 10, VideoCrf = 0, VideoPreset = "veryfast" };
        Check(VideoCommand.Parse("vreverse")?.Operation == ToolOperation.Reverse && VideoCommand.Parse("倒放")?.Operation == ToolOperation.Reverse, "English and Chinese reverse commands parse");
        Check(VideoCommand.Parse("倍速 0.5")?.Speed == .5 && VideoCommand.Parse("vspeed 16")?.Speed == 16, "Speed supports slow motion and high rates");
        foreach (var text in new[] { "vspeed", "vspeed 0", "vspeed 17", "vspeed NaN", "vspeed Infinity", "vspeed 1,5", "vspeed 2 extra", "vreverse extra" })
        {
            try { VideoCommand.Parse(text); throw new Exception("Invalid speed/reverse accepted: " + text); }
            catch (ArgumentException) { }
        }
        Check(VideoCommand.Parse("vspeedy 2") is null, "Unrelated speed prefixes are ignored");
        var source = Path.Combine(directory, "source.mp4");
        await ProcessRunner.RunAsync(ffmpeg, ["-y", "-v", "error", "-f", "lavfi", "-i", "testsrc2=size=96x64:rate=10:duration=2", "-f", "lavfi", "-i",
            "aevalsrc=sin(2*PI*if(lt(t\\,1)\\,440\\,880)*t):s=48000:d=2", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest", source], "playback source", token);
        var original = await Hashes(source);
        var reversed = await VideoOperations.ExecuteAsync(new(ToolOperation.Reverse), source, directory, config, token);
        var reversedInfo = await MediaProbe.ReadAsync(reversed.Path!, config, token);
        Check(reversed.Kind == OutputKind.Video && reversedInfo.AudioCodec == "aac" && Math.Abs(reversedInfo.Duration - 2) < .15,
            "Video reverse preserves duration and an audio track with CPU settings");
        Check((await Hashes(reversed.Path!)).SequenceEqual(original.Reverse()), "Video frames are actually in reverse order");
        Check(await Tone(reversed.Path!, .15, 880) > await Tone(reversed.Path!, .15, 440) * 3, "Reverse also reverses the soundtrack");
        foreach (var rate in new[] { .1, .5, 2, 4, 16 })
        {
            var speed = await VideoOperations.ExecuteAsync(new(ToolOperation.Speed, Speed: rate), source, directory, config, token);
            var info = await MediaProbe.ReadAsync(speed.Path!, config, token);
            Check(speed.Kind == OutputKind.Video && info.AudioCodec == "aac" && Math.Abs(info.Duration - 2 / rate) < Math.Max(.2, .06 * 2 / rate), $"{rate}x video has the expected duration and audio");
            if (rate is .5 or 2)
                Check(await Tone(speed.Path!, .1, 440) > await Tone(speed.Path!, .1, 220) * 3, $"{rate}x keeps audio pitch");
        }
        var silent = Path.Combine(directory, "silent.mp4");
        await ProcessRunner.RunAsync(ffmpeg, ["-y", "-v", "error", "-i", source, "-an", "-c:v", "copy", silent], "silent source", token);
        foreach (var operation in new[] { ToolOperation.Reverse, ToolOperation.Speed })
        {
            var result = await VideoOperations.ExecuteAsync(new(operation, Speed: 2), silent, directory, config, token);
            Check((await MediaProbe.ReadAsync(result.Path!, config, token)).AudioCodec is null, "Silent videos stay silent");
        }
        var large = config;
        large.ReverseBufferMiB = 32;
        // The metadata estimate must reject buffering before FFmpeg is started.
        var longer = Path.Combine(directory, "long.mp4");
        await ProcessRunner.RunAsync(ffmpeg, ["-y", "-v", "error", "-stream_loop", "99", "-i", silent, "-c", "copy", longer], "long source", token);
        try { await VideoOperations.ExecuteAsync(new(ToolOperation.Reverse), longer, directory, large, token); throw new Exception("Reverse exceeded its memory budget."); }
        catch (ArgumentException error) { Check(error.Message.Contains("缓存"), "Large reverses have a recoverable memory-budget error"); }

        var gif = Path.Combine(directory, "variable.gif");
        var baseGif = Path.Combine(directory, "base.gif");
        await ProcessRunner.RunFfmpegAsync(ffmpeg, ["-y", "-v", "error", "-i", source, "-vf", "fps=2", "-loop", "3", baseGif], "GIF source", 2, token);
        await ProcessRunner.RunAsync(gifsicle, [baseGif, "--delay=10", "#0", "--delay=20", "#1", "--delay=30", "#2", "--delay=40", "#3", "-O2", "-o", gif], "variable GIF", token);
        var originalGif = await Hashes(gif);
        var reversedGif = await VideoOperations.ExecuteAsync(new(ToolOperation.Reverse), gif, directory, config, token);
        Check(reversedGif.Kind == OutputKind.Image && Path.GetExtension(reversedGif.Path) == ".gif", "GIF reverse returns GIF");
        Check((await Hashes(reversedGif.Path!)).SequenceEqual(originalGif.Reverse()), "Optimized GIF frames reverse without corrupting composited images");
        var reverseDelays = await Delays(reversedGif.Path!);
        Check(reverseDelays.SequenceEqual(new[] { 40, 30, 20, 10 }), "GIF reverse preserves each frame's variable delay");
        var gifInfo = await ProcessRunner.RunAsync(gifsicle, ["--info", reversedGif.Path!], "inspect reverse GIF", token);
        Check(gifInfo.Contains("loop count 3"), "GIF loop count survives reversal");
        foreach (var rate in new[] { .5, 2d })
        {
            var result = await VideoOperations.ExecuteAsync(new(ToolOperation.Speed, Speed: rate), gif, directory, config, token);
            Check((await Hashes(result.Path!)).SequenceEqual(originalGif), "GIF speed retains every rendered frame");
            Check((await Delays(result.Path!)).SequenceEqual(new[] { 10, 20, 30, 40 }.Select(d => (int)(d / rate))), "GIF speed changes individual delays");
            var gifOutputInfo = await ProcessRunner.RunAsync(gifsicle, ["--info", result.Path!], "inspect speed GIF", token);
            Check(gifOutputInfo.Contains("loop count 3"), "GIF loop count survives speed changes");
        }
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        try { await VideoOperations.ExecuteAsync(new(ToolOperation.Reverse), source, directory, config, cancel.Token); throw new Exception("Cancelled reverse succeeded."); }
        catch (OperationCanceledException) { }
        Console.WriteLine("Playback verification passed: reverse frames/audio, speed timing/pitch, silent video, variable-delay GIFs, loop metadata, memory budget and cancellation.");

        async Task<string[]> Hashes(string path)
        {
            var text = await ProcessRunner.RunFfmpegAsync(ffmpeg, ["-v", "error", "-i", path, "-map", "0:v:0", "-fps_mode", "passthrough", "-f", "framemd5", "-"], "frame hashes", 2, token);
            return text.Split('\n').Where(line => line.Length > 0 && line[0] != '#').Select(line => line.Split(',').Last().Trim()).ToArray();
        }
        async Task<int[]> Delays(string path)
        {
            var json = await ProcessRunner.RunAsync(ExecutableLocator.ResolveProbe(config), ["-v", "error", "-min_delay", "0", "-i", path, "-show_frames", "-of", "json"], "GIF timing", token);
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.GetProperty("frames").EnumerateArray().Select(frame => (int)Math.Round(double.Parse((frame.TryGetProperty("duration_time", out var duration) ? duration : frame.GetProperty("pkt_duration_time")).GetString()!, CultureInfo.InvariantCulture) * 100)).ToArray();
        }
        async Task<double> Tone(string path, double start, int frequency)
        {
            var pcm = Path.Combine(directory, "tone.pcm");
            await ProcessRunner.RunFfmpegAsync(ffmpeg, ["-y", "-v", "error", "-ss", start.ToString(CultureInfo.InvariantCulture), "-i", path, "-t", "0.05", "-map", "0:a:0", "-ac", "1", "-ar", "48000", "-f", "f32le", pcm], "audio pitch", 2, token);
            var bytes = await File.ReadAllBytesAsync(pcm, token);
            double re = 0, im = 0;
            for (var i = 0; i < bytes.Length / 4; i++) { var value = BitConverter.ToSingle(bytes, i * 4); re += value * Math.Cos(i * 2 * Math.PI * frequency / 48000); im += value * Math.Sin(i * 2 * Math.PI * frequency / 48000); }
            return Math.Sqrt(re * re + im * im);
        }
    }
    private static void Check(bool value, string label) { if (!value) throw new Exception(label); Console.WriteLine("PASS " + label); }
}
