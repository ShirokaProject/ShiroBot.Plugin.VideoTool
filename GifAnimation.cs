namespace ShiroBot.Plugin.VideoTool;

// Read timing blocks without decoding pixels. Speed changes only GIF delays,
// preserving palettes, transparency, frame disposal, dimensions and loop metadata.
internal static class GifAnimation
{
    private sealed record Frame(long DelayOffset, long ImageOffset, int Delay);

    internal static async Task<ToolOutput> TransformAsync(VideoCommand command, string input, string directory,
        MediaInfo info, PluginConfig config, CancellationToken token)
    {
        var reverse = command.Operation == ToolOperation.Reverse;
        var frames = ReadFrames(input, token);
        var output = Path.Combine(directory, reverse ? "reversed.gif" : "speed.gif");
        var complete = false;
        try
        {
            if (reverse)
            {
                if ((double)info.Width * info.Height * frames.Count * 4 > config.ReverseBufferMiB * 1048576d)
                    throw new ArgumentException($"GIF 倒放缓存预计超过 {config.ReverseBufferMiB} MiB，请使用较短或较小的动图。");
                await ProcessRunner.RunAsync(ExecutableLocator.Resolve(config.GifsiclePath, "gifsicle"),
                    ["--careful", "--conserve-memory", "--unoptimize", input, "#-1-0", "-O2", "-Okeep-empty", "-o", output], "GIF 倒放", token);
            }
            else
            {
                if (!double.IsFinite(command.Speed) || command.Speed < 0.1 || command.Speed > 16)
                    throw new ArgumentException("倍速范围为 0.1 到 16。");
                await using var source = File.OpenRead(input);
                await using var target = File.Create(output);
                var buffer = new byte[65536];
                double elapsed = 0;
                long writtenDelay = 0;
                foreach (var frame in frames)
                {
                    token.ThrowIfCancellationRequested();
                    // Zero/missing delays are interpreted as 0.1s by common GIF decoders.
                    elapsed += frame.Delay <= 1 ? 10 : frame.Delay;
                    var delay = Math.Max(1, (long)Math.Round(elapsed / command.Speed) - writtenDelay);
                    if (delay > ushort.MaxValue) throw new ArgumentException("倍速后的单帧停留时间超过 GIF 格式上限，请提高倍率。");
                    writtenDelay += delay;
                    if (frame.DelayOffset >= 0)
                    {
                        await CopyUntil(frame.DelayOffset);
                        source.Position += 2;
                        await target.WriteAsync(new byte[] { (byte)delay, (byte)(delay >> 8) }, token);
                    }
                    else
                    {
                        await CopyUntil(frame.ImageOffset);
                        await target.WriteAsync(new byte[] { 0x21, 0xf9, 4, 0, (byte)delay, (byte)(delay >> 8), 0, 0 }, token);
                    }
                }
                await source.CopyToAsync(target, token);
                async Task CopyUntil(long end)
                {
                    while (source.Position < end)
                    {
                        var read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, end - source.Position)), token);
                        if (read == 0) throw new InvalidDataException("GIF 数据不完整。");
                        await target.WriteAsync(buffer.AsMemory(0, read), token);
                    }
                }
            }
            if (!File.Exists(output) || new FileInfo(output).Length == 0) throw new InvalidDataException("没有生成有效的 GIF。");
            if (new FileInfo(output).Length > config.MaxOutputMiB * 1048576L)
                throw new InvalidDataException($"输出超过 {config.MaxOutputMiB} MiB 发送限制。");
            complete = true;
            return new(OutputKind.Image, output, Width: info.Width, Height: info.Height);
        }
        finally { if (!complete) File.Delete(output); }
    }

    private static List<Frame> ReadFrames(string path, CancellationToken token)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream);
        try
        {
            var header = reader.ReadBytes(13);
            if (header.Length != 13 || !(header.AsSpan(0, 6).SequenceEqual("GIF89a"u8) || header.AsSpan(0, 6).SequenceEqual("GIF87a"u8)))
                throw new InvalidDataException("输入不是有效的 GIF。");
            if ((header[10] & 128) != 0) Skip(3 * (1 << ((header[10] & 7) + 1)));
            var frames = new List<Frame>();
            long delayOffset = -1;
            var delay = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var position = stream.Position;
                switch (reader.ReadByte())
                {
                    case 0x3b:
                        if (frames.Count == 0) throw new InvalidDataException("GIF 没有画面。");
                        return frames;
                    case 0x21:
                        if (reader.ReadByte() == 0xf9)
                        {
                            if (reader.ReadByte() != 4) throw new InvalidDataException("GIF 帧控制块无效。");
                            reader.ReadByte();
                            delayOffset = stream.Position;
                            delay = reader.ReadUInt16();
                            reader.ReadByte();
                            if (reader.ReadByte() != 0) throw new InvalidDataException("GIF 帧控制块不完整。");
                        }
                        else SubBlocks();
                        break;
                    case 0x2c:
                        var image = reader.ReadBytes(9);
                        if (image.Length != 9) throw new EndOfStreamException();
                        if ((image[8] & 128) != 0) Skip(3 * (1 << ((image[8] & 7) + 1)));
                        reader.ReadByte(); // LZW code size
                        SubBlocks();
                        frames.Add(new(delayOffset, position, delay));
                        if (frames.Count > 100000) throw new InvalidDataException("GIF 帧数过多，请使用较短动图。");
                        delayOffset = -1;
                        delay = 0;
                        break;
                    default: throw new InvalidDataException("GIF 数据块无效。");
                }
            }
        }
        catch (EndOfStreamException error) { throw new InvalidDataException("GIF 数据不完整。", error); }

        void Skip(int count)
        {
            if (stream.Length - stream.Position < count) throw new EndOfStreamException();
            stream.Position += count;
        }
        void SubBlocks()
        {
            int count;
            while ((count = reader.ReadByte()) != 0) { token.ThrowIfCancellationRequested(); Skip(count); }
        }
    }
}
