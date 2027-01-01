using System.Diagnostics;
using LiveMonitor.Media.Recording;
using Xunit;

namespace LiveMonitor.Media.Tests;

/// <summary>
/// <see cref="FfmpegSegmentMerger"/> 的直接单测：覆盖四条现有真实行为——
/// 不存在路径被过滤、单分片走 File.Move、多分片真实 concat 成功后清理分片、
/// concat 非零退出时保留分片并返回错误。需要 ffmpeg 的用例在本地缺失时跳过，
/// 但在 CI（CI=true）中必须显式失败，避免整批用例静默跳过。
/// </summary>
public sealed class SegmentMergerTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "LiveMonitor.Media.Tests",
        "SegmentMerger",
        Guid.NewGuid().ToString("N"));

    private string? _ffmpegPath;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);

        if (FfmpegLocator.TryLocate(out var ffmpegPath))
        {
            _ffmpegPath = ffmpegPath;
            return Task.CompletedTask;
        }

        // CI 守卫：CI 环境缺少 ffmpeg 时不要静默跳过，直接失败暴露环境缺依赖。
        Assert.False(
            IsCiEnvironment(),
            $"CI 环境必须能定位到 ffmpeg（FfmpegLocator.RelativePath），当前工作目录：{Environment.CurrentDirectory}");
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        try
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return Task.CompletedTask;
    }

    [Fact]
    public async Task MergeAsync_FiltersMissingAndBlankSegments()
    {
        var merger = new FfmpegSegmentMerger(Path.Combine(_directory, "missing-ffmpeg.exe"));
        var segments = new[]
        {
            new RecordedSegment(Path.Combine(_directory, "gone-1.mkv"), TimeSpan.FromSeconds(1), null),
            new RecordedSegment("   ", TimeSpan.FromSeconds(1), null),
            new RecordedSegment(Path.Combine(_directory, "gone-2.mkv"), TimeSpan.Zero, null),
        };

        var result = await merger.MergeAsync(Path.Combine(_directory, "merged.mkv"), segments);

        Assert.False(result.Merged);
        Assert.Equal(0, result.FileSizeBytes);
        Assert.Equal("没有可用的录制分片。", result.ErrorMessage);
        Assert.Equal(TimeSpan.Zero, result.Duration);
        Assert.False(File.Exists(Path.Combine(_directory, "merged.mkv")));
    }

    [Fact]
    public async Task MergeAsync_SingleSegment_MovesFileToOutput()
    {
        if (_ffmpegPath is null)
        {
            return; // 本机缺少 ffmpeg 时跳过；CI 缺 ffmpeg 会在 InitializeAsync 中失败。
        }

        var directory = Path.Combine(_directory, "single");
        Directory.CreateDirectory(directory);
        var partPath = Path.Combine(directory, "part-000.mkv");
        await CreateTestVideoAsync(partPath);
        var payload = await File.ReadAllBytesAsync(partPath);

        // 单分片先用 ffmpeg 校验可读并测真实时长，随后直接 File.Move 搬移（不跑 concat）。
        var merger = new FfmpegSegmentMerger(_ffmpegPath);
        var outputPath = Path.Combine(directory, "nested", "merged.mkv");

        var result = await merger.MergeAsync(
            outputPath,
            new[] { new RecordedSegment(partPath, TimeSpan.FromSeconds(1.25), null) });

        Assert.True(result.Merged, result.ErrorMessage);
        Assert.Null(result.ErrorMessage);
        Assert.InRange(result.Duration.TotalSeconds, 0.8, 1.2);
        Assert.Equal(payload.Length, result.FileSizeBytes);
        Assert.True(File.Exists(outputPath));
        Assert.Equal(payload, await File.ReadAllBytesAsync(outputPath));
        Assert.False(File.Exists(partPath));
    }

    [Fact]
    public async Task MergeAsync_MultipleSegments_ConcatenatesAndDeletesParts()
    {
        if (_ffmpegPath is null)
        {
            return; // 本机缺少 ffmpeg 时跳过；CI 缺 ffmpeg 会在 InitializeAsync 中失败。
        }

        var directory = Path.Combine(_directory, "concat");
        Directory.CreateDirectory(directory);
        var firstPath = Path.Combine(directory, "part-000.mkv");
        var secondPath = Path.Combine(directory, "part-001.mkv");
        await CreateTestVideoAsync(firstPath);
        await CreateTestVideoAsync(secondPath);

        var merger = new FfmpegSegmentMerger(_ffmpegPath);
        var outputPath = Path.Combine(directory, "merged.mkv");

        var result = await merger.MergeAsync(
            outputPath,
            new[]
            {
                new RecordedSegment(firstPath, TimeSpan.FromSeconds(1), null),
                new RecordedSegment(secondPath, TimeSpan.FromSeconds(1), null),
            });

        Assert.True(result.Merged, result.ErrorMessage);
        Assert.Null(result.ErrorMessage);
        Assert.True(File.Exists(outputPath));
        Assert.True(result.FileSizeBytes > 0);
        Assert.Equal(new FileInfo(outputPath).Length, result.FileSizeBytes);
        // 两段各 1 秒的视频，合并后内容时长应接近 2 秒（允许 ffmpeg 测量的少量偏差）。
        Assert.InRange(result.Duration.TotalSeconds, 1.8, 2.2);
        Assert.False(File.Exists(firstPath));
        Assert.False(File.Exists(secondPath));
        Assert.False(File.Exists(outputPath + ".concat.txt"));
        // 合并产物必须是 ffmpeg 可解码的 matroska 文件。
        Assert.Equal(0, await RunFfmpegAsync(new[] { "-v", "error", "-i", outputPath, "-f", "null", "-" }));

        // 合并成功时落盘时间轴映射 sidecar，供剪辑台把弹幕/高能偏移换算到合并时间轴。
        var offsetMap = SegmentOffsetMapFile.TryLoad(outputPath);
        Assert.NotNull(offsetMap);
        Assert.Equal(2, offsetMap!.Segments.Count);
        Assert.InRange(offsetMap.TotalContentSeconds, 1.8, 2.2);
        Assert.Equal(TimeSpan.FromSeconds(0.5), offsetMap.MapOffset(TimeSpan.FromSeconds(0.5)));
    }

    [Fact]
    public async Task MergeAsync_SingleSegment_RemovesStaleOffsetMap()
    {
        if (_ffmpegPath is null)
        {
            return; // 本机缺少 ffmpeg 时跳过；CI 缺 ffmpeg 会在 InitializeAsync 中失败。
        }

        var directory = Path.Combine(_directory, "single");
        Directory.CreateDirectory(directory);
        var partPath = Path.Combine(directory, "part-000.mkv");
        await CreateTestVideoAsync(partPath);

        var outputPath = Path.Combine(directory, "single.mkv");
        // 模拟上一次多段合并遗留的映射表：单段直接搬移后必须清掉，否则剪辑台会错误换算时间轴。
        SegmentOffsetMapFile.Write(
            outputPath,
            SegmentOffsetMap.Create(
                new[] { new RecordedSegment(partPath, TimeSpan.FromSeconds(1), null) },
                new[] { TimeSpan.Zero }));
        Assert.NotNull(SegmentOffsetMapFile.TryLoad(outputPath));

        var merger = new FfmpegSegmentMerger(_ffmpegPath);
        var result = await merger.MergeAsync(
            outputPath,
            new[] { new RecordedSegment(partPath, TimeSpan.FromSeconds(1), null) });

        Assert.True(result.Merged, result.ErrorMessage);
        Assert.Null(SegmentOffsetMapFile.TryLoad(outputPath));
    }

    [Fact]
    public async Task MergeAsync_ConcatFailure_KeepsSegmentsAndReportsError()
    {
        if (_ffmpegPath is null)
        {
            return; // 本机缺少 ffmpeg 时跳过；CI 缺 ffmpeg 会在 InitializeAsync 中失败。
        }

        var directory = Path.Combine(_directory, "failure");
        Directory.CreateDirectory(directory);
        var firstPath = Path.Combine(directory, "part-000.mkv");
        var secondPath = Path.Combine(directory, "part-001.mkv");
        // 非法媒体内容：时长测量失败保留原时长，concat 阶段 ffmpeg 非零退出。
        await File.WriteAllBytesAsync(firstPath, new byte[] { 0x00, 0x01, 0x02, 0x03 });
        await File.WriteAllBytesAsync(secondPath, new byte[] { 0x04, 0x05, 0x06, 0x07 });

        var logs = new List<string>();
        var merger = new FfmpegSegmentMerger(_ffmpegPath, logs.Add);
        var outputPath = Path.Combine(directory, "merged.mkv");

        var result = await merger.MergeAsync(
            outputPath,
            new[]
            {
                new RecordedSegment(firstPath, TimeSpan.FromSeconds(1), null),
                new RecordedSegment(secondPath, TimeSpan.FromSeconds(1), null),
            });

        Assert.False(result.Merged);
        Assert.Equal("分片均无法解析，已保留原文件。", result.ErrorMessage);
        Assert.Equal(TimeSpan.Zero, result.Duration);
        // 两段都不可解码：在测量阶段就被识别为损坏分片，直接保留原文件，不再尝试 concat。
        Assert.Equal(new FileInfo(firstPath).Length + new FileInfo(secondPath).Length, result.FileSizeBytes);
        Assert.True(File.Exists(firstPath), "合并失败时第一个分片应保留。");
        Assert.True(File.Exists(secondPath), "合并失败时第二个分片应保留。");
        Assert.False(File.Exists(outputPath + ".concat.txt"));
    }

    [Fact]
    public async Task MergeAsync_ZeroByteSegment_IsSkippedAndReportsWarning()
    {
        if (_ffmpegPath is null)
        {
            return; // 本机缺少 ffmpeg 时跳过；CI 缺 ffmpeg 会在 InitializeAsync 中失败。
        }

        var directory = Path.Combine(_directory, "zero-byte");
        Directory.CreateDirectory(directory);
        var validPath = Path.Combine(directory, "part-000.mkv");
        var zeroPath = Path.Combine(directory, "part-001.mkv");
        await CreateTestVideoAsync(validPath);
        await File.WriteAllBytesAsync(zeroPath, Array.Empty<byte>());

        // 剔除 0 字节分片后只剩一个有效分片：先测真实时长，再走 File.Move 快路径。
        var merger = new FfmpegSegmentMerger(_ffmpegPath);
        var outputPath = Path.Combine(directory, "merged.mkv");

        var result = await merger.MergeAsync(
            outputPath,
            new[]
            {
                new RecordedSegment(validPath, TimeSpan.FromSeconds(2), null),
                new RecordedSegment(zeroPath, TimeSpan.FromSeconds(1), null),
            });

        Assert.True(result.Merged, result.ErrorMessage);
        Assert.NotNull(result.Warning);
        Assert.Contains("0 字节", result.Warning);
        Assert.InRange(result.Duration.TotalSeconds, 0.8, 1.2);
        Assert.True(File.Exists(outputPath));
        Assert.False(File.Exists(validPath));
        // 被跳过的 0 字节分片原样保留，便于排查。
        Assert.True(File.Exists(zeroPath));
    }

    [Fact]
    public async Task MergeAsync_CorruptLastSegment_DropsTailOnceAndMergesRemainder()
    {
        if (_ffmpegPath is null)
        {
            return; // 本机缺少 ffmpeg 时跳过；CI 缺 ffmpeg 会在 InitializeAsync 中失败。
        }

        var directory = Path.Combine(_directory, "corrupt-tail");
        Directory.CreateDirectory(directory);
        var firstPath = Path.Combine(directory, "part-000.mkv");
        var secondPath = Path.Combine(directory, "part-001.mkv");
        var corruptPath = Path.Combine(directory, "part-002.mkv");
        await CreateTestVideoAsync(firstPath);
        await CreateTestVideoAsync(secondPath);
        // 非空但内容非法：预检不剔除，靠尾部降级重试兜底。
        await File.WriteAllBytesAsync(corruptPath, new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x00 });

        var logs = new List<string>();
        var merger = new FfmpegSegmentMerger(_ffmpegPath, logs.Add);
        var outputPath = Path.Combine(directory, "merged.mkv");

        var result = await merger.MergeAsync(
            outputPath,
            new[]
            {
                new RecordedSegment(firstPath, TimeSpan.FromSeconds(1), null),
                new RecordedSegment(secondPath, TimeSpan.FromSeconds(1), null),
                new RecordedSegment(corruptPath, TimeSpan.FromSeconds(1), null),
            });

        Assert.True(result.Merged, result.ErrorMessage);
        Assert.NotNull(result.Warning);
        Assert.Contains("无法解析", result.Warning);
        Assert.Contains("part-002.mkv", result.Warning);
        Assert.Equal(0, await RunFfmpegAsync(new[] { "-v", "error", "-i", outputPath, "-f", "null", "-" }));
        Assert.False(File.Exists(firstPath));
        Assert.False(File.Exists(secondPath));
        Assert.True(File.Exists(corruptPath), "降级合并应保留损坏的末尾分片供排查。");
    }

    [Fact]
    public async Task MergeAsync_SingleSegment_WithZeroDuration_MeasuresActualDuration()
    {
        if (_ffmpegPath is null)
        {
            return; // 本机缺少 ffmpeg 时跳过；CI 缺 ffmpeg 会在 InitializeAsync 中失败。
        }

        var directory = Path.Combine(_directory, "single-probe");
        Directory.CreateDirectory(directory);
        var partPath = Path.Combine(directory, "part-000.mkv");
        await CreateTestVideoAsync(partPath);
        var expectedBytes = await File.ReadAllBytesAsync(partPath);

        var merger = new FfmpegSegmentMerger(_ffmpegPath);
        var outputPath = Path.Combine(directory, "merged.mkv");

        var result = await merger.MergeAsync(
            outputPath,
            new[] { new RecordedSegment(partPath, TimeSpan.Zero, null) });

        Assert.True(result.Merged, result.ErrorMessage);
        Assert.InRange(result.Duration.TotalSeconds, 0.8, 1.2);
        Assert.Equal(expectedBytes.Length, result.FileSizeBytes);
        Assert.True(File.Exists(outputPath));
        Assert.Equal(expectedBytes, await File.ReadAllBytesAsync(outputPath));
        Assert.False(File.Exists(partPath));
    }

    [Fact]
    public async Task MergeAsync_SingleSegment_CorruptFile_FailsAndKeepsOriginalPart()
    {
        if (_ffmpegPath is null)
        {
            return; // 本机缺少 ffmpeg 时跳过；CI 缺 ffmpeg 会在 InitializeAsync 中失败。
        }

        var directory = Path.Combine(_directory, "single-corrupt");
        Directory.CreateDirectory(directory);
        var partPath = Path.Combine(directory, "part-000.mkv");
        var corruptBytes = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x01, 0x02 };
        await File.WriteAllBytesAsync(partPath, corruptBytes);

        var merger = new FfmpegSegmentMerger(_ffmpegPath);
        var outputPath = Path.Combine(directory, "merged.mkv");

        var result = await merger.MergeAsync(
            outputPath,
            new[] { new RecordedSegment(partPath, TimeSpan.Zero, null) });

        Assert.False(result.Merged);
        Assert.Equal("分片均无法解析，已保留原文件。", result.ErrorMessage);
        Assert.Equal(corruptBytes.Length, result.FileSizeBytes);
        Assert.True(File.Exists(partPath));
        Assert.False(File.Exists(outputPath));
    }

    [Fact]
    public async Task MergeAsync_WhenFfmpegFails_DoesNotLeavePartialTargetFileOnDisk()
    {
        var directory = Path.Combine(_directory, "partial-failure");
        Directory.CreateDirectory(directory);
        var firstPath = Path.Combine(directory, "part-000.mkv");
        var secondPath = Path.Combine(directory, "part-001.mkv");
        await File.WriteAllBytesAsync(firstPath, new byte[] { 0x10, 0x20, 0x30, 0x40 });
        await File.WriteAllBytesAsync(secondPath, new byte[] { 0x50, 0x60, 0x70, 0x80 });

        var measureArgsLog = Path.Combine(directory, "measure-args.txt");
        var concatArgsLog = Path.Combine(directory, "concat-args.txt");
        var fakeFfmpeg = Path.Combine(directory, "fake-ffmpeg.cmd");
        // 测时长阶段成功返回 1 秒；concat 阶段先往目标路径写半截字节再非零退出，模拟中途失败。
        var script = string.Join(
            "\r\n",
            "@echo off",
            "setlocal enabledelayedexpansion",
            "set \"ARGS=%*\"",
            "set \"LAST=\"",
            "for %%A in (%*) do set \"LAST=%%~A\"",
            "echo !ARGS! | findstr /C:\"-progress\" >nul",
            "if !errorlevel! equ 0 (",
            $"  echo !ARGS!>>\"{measureArgsLog}\"",
            "  echo out_time_us=1000000",
            "  exit /b 0",
            ")",
            $"echo !ARGS!>>\"{concatArgsLog}\"",
            "echo partial-corrupt-data>\"!LAST!\"",
            "echo simulated concat failure 1>&2",
            "exit /b 1");
        await File.WriteAllTextAsync(fakeFfmpeg, script);

        var merger = new FfmpegSegmentMerger(fakeFfmpeg);
        var outputPath = Path.Combine(directory, "merged.mkv");

        var result = await merger.MergeAsync(
            outputPath,
            new[]
            {
                new RecordedSegment(firstPath, TimeSpan.Zero, null),
                new RecordedSegment(secondPath, TimeSpan.Zero, null),
            });

        Assert.False(result.Merged);
        Assert.False(File.Exists(outputPath), "合并失败后目标路径不应残留半成品文件。");
        Assert.False(File.Exists(outputPath + ".merging.tmp"), "合并失败后临时输出文件应被清理。");
        Assert.False(File.Exists(outputPath + ".concat.txt"), "合并失败后 concat 清单文件应被清理。");
        Assert.True(File.Exists(firstPath));
        Assert.True(File.Exists(secondPath));
        Assert.Contains("-nostdin", await File.ReadAllTextAsync(measureArgsLog));
        Assert.Contains("-nostdin", await File.ReadAllTextAsync(concatArgsLog));
    }

    [Fact]
    public async Task MergeAsync_WhenFfmpegFails_PreservesExistingTargetFile()
    {
        var directory = Path.Combine(_directory, "preserve-existing");
        Directory.CreateDirectory(directory);
        var firstPath = Path.Combine(directory, "part-000.mkv");
        var secondPath = Path.Combine(directory, "part-001.mkv");
        await File.WriteAllBytesAsync(firstPath, new byte[] { 0x10, 0x20, 0x30, 0x40 });
        await File.WriteAllBytesAsync(secondPath, new byte[] { 0x50, 0x60, 0x70, 0x80 });

        var outputPath = Path.Combine(directory, "merged.mkv");
        var originalContent = "existing-valid-recording"u8.ToArray();
        await File.WriteAllBytesAsync(outputPath, originalContent);

        var fakeFfmpeg = Path.Combine(directory, "fake-ffmpeg.cmd");
        var script = string.Join(
            "\r\n",
            "@echo off",
            "setlocal enabledelayedexpansion",
            "set \"ARGS=%*\"",
            "set \"LAST=\"",
            "for %%A in (%*) do set \"LAST=%%~A\"",
            "echo !ARGS! | findstr /C:\"-progress\" >nul",
            "if !errorlevel! equ 0 (",
            "  echo out_time_us=1000000",
            "  exit /b 0",
            ")",
            "echo corrupted-overwrite>\"!LAST!\"",
            "exit /b 1");
        await File.WriteAllTextAsync(fakeFfmpeg, script);

        var merger = new FfmpegSegmentMerger(fakeFfmpeg);
        var result = await merger.MergeAsync(
            outputPath,
            new[]
            {
                new RecordedSegment(firstPath, TimeSpan.Zero, null),
                new RecordedSegment(secondPath, TimeSpan.Zero, null),
            });

        Assert.False(result.Merged);
        Assert.Equal(originalContent, await File.ReadAllBytesAsync(outputPath));
        Assert.False(File.Exists(outputPath + ".merging.tmp"));
    }

    [Fact]
    public async Task MergeAsync_AudioOnlySegments_MeasuresAndMergesSuccessfully()
    {
        if (_ffmpegPath is null)
        {
            return; // 本机缺少 ffmpeg 时跳过；CI 缺 ffmpeg 会在 InitializeAsync 中失败。
        }

        var directory = Path.Combine(_directory, "audio-only");
        Directory.CreateDirectory(directory);
        var firstPath = Path.Combine(directory, "part-000.mkv");
        var secondPath = Path.Combine(directory, "part-001.mkv");
        await CreateTestAudioOnlyAsync(firstPath);
        await CreateTestAudioOnlyAsync(secondPath);

        var merger = new FfmpegSegmentMerger(_ffmpegPath);
        var outputPath = Path.Combine(directory, "merged-audio.mkv");

        var result = await merger.MergeAsync(
            outputPath,
            new[]
            {
                new RecordedSegment(firstPath, TimeSpan.Zero, null),
                new RecordedSegment(secondPath, TimeSpan.Zero, null),
            });

        Assert.True(result.Merged, result.ErrorMessage);
        Assert.Null(result.ErrorMessage);
        Assert.InRange(result.Duration.TotalSeconds, 1.8, 2.2);
        Assert.True(File.Exists(outputPath));
        Assert.True(result.FileSizeBytes > 0);
        Assert.False(File.Exists(firstPath));
        Assert.False(File.Exists(secondPath));
        Assert.False(File.Exists(outputPath + ".merging.tmp"));
        Assert.Equal(0, await RunFfmpegAsync(new[] { "-v", "error", "-i", outputPath, "-f", "null", "-" }));
    }

    [Theory]
    [InlineData(-1L, 120)]
    [InlineData(0L, 120)]
    [InlineData(100L * 1024 * 1024, 125)]
    [InlineData(10L * 1024 * 1024 * 1024, 632)]
    [InlineData(100L * 1024 * 1024 * 1024, 3600)]
    public void ComputeMergeTimeout_ScalesWithTotalBytesAndClampsBounds(long totalSizeBytes, int expectedSeconds)
    {
        Assert.Equal(
            TimeSpan.FromSeconds(expectedSeconds),
            FfmpegSegmentMerger.ComputeMergeTimeout(totalSizeBytes));
    }

    [Fact]
    public async Task MergeAsync_WithProcessJobGuard_AssignsAndMergesSuccessfully()
    {
        if (_ffmpegPath is null)
        {
            return; // 本机缺少 ffmpeg 时跳过；CI 缺 ffmpeg 会在 InitializeAsync 中失败。
        }

        var directory = Path.Combine(_directory, "job-guard");
        Directory.CreateDirectory(directory);
        var firstPath = Path.Combine(directory, "part-000.mkv");
        var secondPath = Path.Combine(directory, "part-001.mkv");
        await CreateTestVideoAsync(firstPath);
        await CreateTestVideoAsync(secondPath);

        using var jobGuard = new ProcessJobGuard();
        var merger = new FfmpegSegmentMerger(_ffmpegPath, jobGuard: jobGuard);
        var outputPath = Path.Combine(directory, "merged-guarded.mkv");

        var result = await merger.MergeAsync(
            outputPath,
            new[]
            {
                new RecordedSegment(firstPath, TimeSpan.Zero, null),
                new RecordedSegment(secondPath, TimeSpan.Zero, null),
            });

        Assert.True(result.Merged, result.ErrorMessage);
        Assert.InRange(result.Duration.TotalSeconds, 1.8, 2.2);
        Assert.True(File.Exists(outputPath));
        Assert.False(File.Exists(outputPath + ".merging.tmp"));
    }

    [Fact]
    public async Task MergeAsync_WhenDurationProbeHangsOnStdout_TimesOutWithoutDeadlocking()
    {
        var directory = Path.Combine(_directory, "probe-hang");
        Directory.CreateDirectory(directory);
        var partPath = Path.Combine(directory, "part-000.mkv");
        await File.WriteAllBytesAsync(partPath, new byte[] { 0x10, 0x20, 0x30, 0x40 });

        var fakeFfmpeg = Path.Combine(directory, "hang-ffmpeg.cmd");
        var script = string.Join(
            "\r\n",
            "@echo off",
            "ping -n 10 127.0.0.1 >nul",
            "exit /b 0");
        await File.WriteAllTextAsync(fakeFfmpeg, script);

        var merger = new FfmpegSegmentMerger(fakeFfmpeg)
        {
            MeasureTimeoutOverride = TimeSpan.FromMilliseconds(250),
        };
        var outputPath = Path.Combine(directory, "merged.mkv");

        var result = await merger.MergeAsync(
            outputPath,
            new[] { new RecordedSegment(partPath, TimeSpan.Zero, null) })
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(result.Merged);
        Assert.Equal("分片均无法解析，已保留原文件。", result.ErrorMessage);
        Assert.True(File.Exists(partPath));
    }

    [Fact]
    public async Task MergeAsync_SingleSegment_WhenProbeExitsNonZeroAfterPartialFrames_RemuxesInsteadOfRawMove()
    {
        var directory = Path.Combine(_directory, "single-dirty-tail");
        Directory.CreateDirectory(directory);
        var partPath = Path.Combine(directory, "part-000.mkv");
        await File.WriteAllBytesAsync(partPath, "corrupted-tail-bytes"u8.ToArray());

        var concatCalled = Path.Combine(directory, "concat-called.txt");
        var fakeFfmpeg = Path.Combine(directory, "dirty-ffmpeg.cmd");
        // 测时长阶段报出 1 秒可读帧但以 exit 1 退出（尾部截断）；随后应强制走 concat 重封装而非直接 File.Move。
        var script = string.Join(
            "\r\n",
            "@echo off",
            "setlocal enabledelayedexpansion",
            "set \"ARGS=%*\"",
            "set \"LAST=\"",
            "for %%A in (%*) do set \"LAST=%%~A\"",
            "echo !ARGS! | findstr /C:\"-progress\" >nul",
            "if !errorlevel! equ 0 (",
            "  echo out_time_us=1000000",
            "  exit /b 1",
            ")",
            $"echo remuxed>\"{concatCalled}\"",
            "echo clean-remuxed-video>\"!LAST!\"",
            "exit /b 0");
        await File.WriteAllTextAsync(fakeFfmpeg, script);

        var merger = new FfmpegSegmentMerger(fakeFfmpeg);
        var outputPath = Path.Combine(directory, "merged.mkv");

        var result = await merger.MergeAsync(
            outputPath,
            new[] { new RecordedSegment(partPath, TimeSpan.Zero, null) });

        Assert.True(result.Merged, result.ErrorMessage);
        Assert.True(File.Exists(concatCalled), "探测非零退出的残缺单分片必须经过 ffmpeg 重封装而非直接 File.Move。");
        Assert.True(File.Exists(outputPath));
        Assert.False(File.Exists(partPath));
    }

    private async Task CreateTestVideoAsync(string path)
    {
        var exitCode = await RunFfmpegAsync(
            new[]
            {
                "-y", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "testsrc=duration=1:size=160x120:rate=10",
                "-c:v", "mpeg4", "-q:v", "5",
                path,
            });
        Assert.Equal(0, exitCode);
        Assert.True(File.Exists(path));
    }

    private async Task CreateTestAudioOnlyAsync(string path)
    {
        var exitCode = await RunFfmpegAsync(
            new[]
            {
                "-y", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "sine=frequency=440:duration=1",
                "-vn", "-c:a", "aac", "-b:a", "64k",
                path,
            });
        Assert.Equal(0, exitCode);
        Assert.True(File.Exists(path));
    }

    private async Task<int> RunFfmpegAsync(IReadOnlyList<string> arguments)
    {
        var startInfo = new ProcessStartInfo(_ffmpegPath!)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动 ffmpeg。");
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        _ = await stderrTask;
        return process.ExitCode;
    }

    private static bool IsCiEnvironment()
        => string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase);
}
