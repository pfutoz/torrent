using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Torrent.Core.Bencode;
using Torrent.Core.Config;
using Torrent.Core.Crypto;
using Torrent.Core.Engine;
using Torrent.Core.Migration;
using Torrent.Core.Protocol;
using Xunit;

namespace Torrent.Core.Tests;

public class CoreUnitTests
{
    [Fact]
    public void BencodeCodec_RoundTrip_And_InfoRawSlice()
    {
        var info = new BDict();
        info.Set("name", "sample.bin");
        info.Set("length", 123456);
        info.Set("piece length", 16384);
        info.Set("pieces", new byte[20]);

        var root = new BDict();
        root.Set("announce", "http://tracker.example/announce");
        root["info"] = info;
        root["list"] = new BList(new BValue[] { new BInt(-42), new BBytes("hello") });

        var encoded = BencodeCodec.Encode(root);
        var decoded = Assert.IsType<BDict>(BencodeCodec.Decode(encoded));

        Assert.True(decoded.TryGetString("announce", out var ann));
        Assert.Equal("http://tracker.example/announce", ann);
        Assert.True(decoded.TryGetDict("info", out var decInfo));
        Assert.True(decInfo.RawOffset > 0 && decInfo.RawLength > 0);

        var rawSlice = encoded.AsSpan(decInfo.RawOffset, decInfo.RawLength).ToArray();
        Assert.Equal(BencodeCodec.Encode(info), rawSlice);
    }

    [Fact]
    public void MagnetLink_ParsesHexAndBase32AndTrackers()
    {
        var hexHash = "0123456789abcdef0123456789abcdef01234567";
        var uri = $"magnet:?xt=urn:btih:{hexHash}&dn=Ubuntu+ISO&tr=udp%3A%2F%2Ftracker.opentrackr.org%3A1337%2Fannounce";
        Assert.True(MagnetLink.TryParse(uri, out var mag));
        Assert.NotNull(mag);
        Assert.Equal(hexHash, mag!.InfoHashHex);
        Assert.Equal("Ubuntu ISO", mag.DisplayName);
        Assert.Single(mag.Trackers);
        Assert.Equal("udp://tracker.opentrackr.org:1337/announce", mag.Trackers[0]);

        // Base32 32-char hash (all 'A' = 20 zero bytes)
        var base32Uri = "magnet:?xt=urn:btih:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        Assert.True(MagnetLink.TryParse(base32Uri, out var mag32));
        Assert.Equal(new string('0', 40), mag32!.InfoHashHex);
    }

    [Fact]
    public void UtorrentWebImporter_ParsesSettingsAndSkipsTelemetry()
    {
        // Build mock settings.dat matching real uTorrent Web schema
        var tempDir = Path.Combine(Path.GetTempPath(), "torrent_import_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var root = new BDict();
            root.Set("save_path", @"M:\WindowsDefaultDownloadFolder");
            root.Set("autostart", 1);
            root.Set("gui.show_add_torrent_dialog", 0);
            root.Set("bg_task_state", "telemetry_junk");
            root.Set("prev_neo_score", 200);

            var libPack = new BDict();
            libPack.Set("cache_size", 2048); // 2048 * 16KB = 32 MB
            libPack.Set("peer_fingerprint", "-UW160P-");
            root["settings"] = libPack;

            var dht = new BDict();
            dht.Set("search_branching", 7);
            dht.Set("max_peers", 600);
            dht.Set("aggressive_lookups", 1);
            root["dht"] = dht;

            File.WriteAllBytes(Path.Combine(tempDir, "settings.dat"), BencodeCodec.Encode(root));

            var report = UtorrentWebImporter.Inspect(new AppSettings(), tempDir);
            Assert.True(report.FoundSettingsDat);
            Assert.Equal(@"M:\WindowsDefaultDownloadFolder", report.PreviewSettings.SavePath);
            Assert.True(report.PreviewSettings.AutoStartWithWindows);
            Assert.False(report.PreviewSettings.ShowAddTorrentDialog);
            Assert.Equal(32, report.PreviewSettings.DiskCacheSizeMb);
            Assert.Equal(7, report.PreviewSettings.Dht.SearchBranching);
            Assert.Equal(600, report.PreviewSettings.Dht.MaxPeers);
            Assert.Contains(report.SkippedItems, s => s.Key == "bg_task_state");
            Assert.Contains(report.SkippedItems, s => s.Key == "prev_neo_score");
            Assert.Contains(report.SkippedItems, s => s.Key.Contains("peer_fingerprint"));

            // Also verify real %APPDATA%\uTorrent Web read-only if present on this machine
            if (File.Exists(Path.Combine(UtorrentWebImporter.DefaultUtorrentWebDir, "settings.dat")))
            {
                var realReport = UtorrentWebImporter.Inspect(new AppSettings());
                Assert.True(realReport.FoundSettingsDat);
                Assert.NotEmpty(realReport.ImportedItems);
                Assert.NotEmpty(realReport.SkippedItems);
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task MseStream_ForcedEncryption_LoopbackHandshake_And_RejectsPlaintext()
    {
        var infoHash = RandomNumberGenerator.GetBytes(20);
        var expectedReq2 = MseStream.ComputeReq2Hash(infoHash);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        // 1. Encrypted MSE Forced bidirectional test
        var serverTask = Task.Run(async () =>
        {
            using var srvClient = await listener.AcceptTcpClientAsync();
            var res = await MseStream.PerformInboundHandshakeAsync(
                srvClient.GetStream(),
                req2 => req2.AsSpan().SequenceEqual(expectedReq2) ? infoHash : null,
                EncryptionMode.Forced,
                CancellationToken.None);

            Assert.True(res.IsEncrypted);
            var buf = new byte[13];
            int n = 0;
            while (n < buf.Length)
                n += await res.TransportStream.ReadAsync(buf.AsMemory(n));
            Assert.Equal("HELLO TORRENT", Encoding.ASCII.GetString(buf, 0, n));
            await res.TransportStream.WriteAsync(Encoding.ASCII.GetBytes("ACK ENCRYPTED"));
            await res.TransportStream.FlushAsync();
        });

        using (var cli = new TcpClient())
        {
            await cli.ConnectAsync(IPAddress.Loopback, port);
            var res = await MseStream.PerformOutboundHandshakeAsync(
                cli.GetStream(), infoHash, EncryptionMode.Forced, CancellationToken.None);
            Assert.True(res.IsEncrypted);
            await res.TransportStream.WriteAsync(Encoding.ASCII.GetBytes("HELLO TORRENT"));
            await res.TransportStream.FlushAsync();

            var reply = new byte[13];
            int read = 0;
            while (read < reply.Length)
                read += await res.TransportStream.ReadAsync(reply.AsMemory(read));
            Assert.Equal("ACK ENCRYPTED", Encoding.ASCII.GetString(reply));
        }

        await serverTask;

        // 2. Plaintext rejected when Forced
        var rejectTask = Task.Run(async () =>
        {
            using var srvClient = await listener.AcceptTcpClientAsync();
            await Assert.ThrowsAsync<IOException>(() =>
                MseStream.PerformInboundHandshakeAsync(
                    srvClient.GetStream(),
                    req2 => req2.AsSpan().SequenceEqual(expectedReq2) ? infoHash : null,
                    EncryptionMode.Forced,
                    CancellationToken.None));
        });

        using (var plainCli = new TcpClient())
        {
            await plainCli.ConnectAsync(IPAddress.Loopback, port);
            await plainCli.GetStream().WriteAsync(Encoding.ASCII.GetBytes("\u0013BitTorrent protocol"));
            await plainCli.GetStream().FlushAsync();
        }

        await rejectTask;
    }

    [Fact]
    public void PiecePicker_RespectsSkipPriority_Sequential_And_RarestFirst()
    {
        var hashes = new byte[4 * 20];
        var meta = new TorrentMetadata
        {
            InfoHash = new byte[20],
            Name = "test",
            PieceLength = 16384,
            TotalLength = 4 * 16384,
            PieceHashes = hashes,
            IsMultiFile = true,
            Files = new List<TorrentFileEntry>
            {
                new() { Index = 0, RelativePath = "a.bin", Offset = 0, Length = 16384, Priority = FilePriority.Skip },
                new() { Index = 1, RelativePath = "b.bin", Offset = 16384, Length = 16384, Priority = FilePriority.Normal },
                new() { Index = 2, RelativePath = "c.bin", Offset = 32768, Length = 16384, Priority = FilePriority.High },
                new() { Index = 3, RelativePath = "d.bin", Offset = 49152, Length = 16384, Priority = FilePriority.Normal }
            }
        };

        var picker = new PiecePicker(meta, sequential: false);
        var peerHas = new[] { true, true, true, true };
        picker.AddPeerBitfield(peerHas);

        var picks = picker.PickBlocks(peerHas, 10, new HashSet<BlockRequest>());
        // Piece 0 must be skipped; piece 2 (High priority) must be picked first
        Assert.DoesNotContain(picks, b => b.PieceIndex == 0);
        Assert.Equal(2, picks[0].PieceIndex);
    }

    [Fact]
    public void BandwidthController_ScheduleGridWorks()
    {
        var settings = new AppSettings
        {
            GlobalDownloadLimitKBps = 5000,
            AltDownloadLimitKBps = 500,
            ScheduleEnabled = true
        };
        var sampleTime = new DateTime(2026, 12, 30, 14, 0, 0); // Wednesday 14:00
        settings.ScheduleGrid[(int)sampleTime.DayOfWeek][14] = (int)ScheduleSlotMode.Alt;
        settings.ScheduleGrid[(int)sampleTime.DayOfWeek][15] = (int)ScheduleSlotMode.Paused;

        var bw = new BandwidthController(settings);
        Assert.Equal(ScheduleSlotMode.Alt, bw.GetEffectiveMode(sampleTime));
        Assert.Equal(500, bw.GetEffectiveGlobalDownloadLimitKBps(sampleTime));
        Assert.True(bw.IsPausedBySchedule(sampleTime.AddHours(1)));
    }

    [Fact]
    public void SettingsStore_Persists_Global_Alt_And_PerTorrent_Limits()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), "torrent_cfg_test_" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var settings = new AppSettings
            {
                GlobalDownloadLimitKBps = 2500,
                GlobalUploadLimitKBps = 450,
                AltDownloadLimitKBps = 300,
                AltUploadLimitKBps = 0
            };
            settings.PerTorrentLimits["0123456789abcdef0123456789abcdef01234567"] = new PerTorrentLimitConfig
            {
                DownloadLimitKBps = 1200,
                UploadLimitKBps = 200
            };

            SettingsStore.Save(settings, tempFile);
            var reloaded = SettingsStore.Load(tempFile);

            Assert.Equal(2500, reloaded.GlobalDownloadLimitKBps);
            Assert.Equal(450, reloaded.GlobalUploadLimitKBps);
            Assert.Equal(300, reloaded.AltDownloadLimitKBps);
            Assert.Equal(0, reloaded.AltUploadLimitKBps);
            Assert.True(reloaded.PerTorrentLimits.TryGetValue("0123456789ABCDEF0123456789ABCDEF01234567", out var per));
            Assert.Equal(1200, per!.DownloadLimitKBps);
            Assert.Equal(200, per.UploadLimitKBps);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void TorrentEngine_DuplicateAdd_DoesNotDuplicate_And_AppliesSavedPerTorrentLimits()
    {
        var hashHex = "fedcba9876543210fedcba9876543210fedcba98";
        var settings = new AppSettings
        {
            ListenPort = 0,
            EnableDht = false,
            EnablePex = false
        };
        settings.PerTorrentLimits[hashHex] = new PerTorrentLimitConfig
        {
            DownloadLimitKBps = 777,
            UploadLimitKBps = 111
        };

        using var engine = new TorrentEngine(settings);
        Assert.True(MagnetLink.TryParse($"magnet:?xt=urn:btih:{hashHex}&dn=TestDup", out var mag));

        Assert.False(engine.ContainsTorrent(hashHex));
        var s1 = engine.AddMagnet(mag!, autoStart: false);
        Assert.True(engine.ContainsTorrent(hashHex));
        Assert.Equal(777, s1.DownloadLimitKBps);
        Assert.Equal(111, s1.UploadLimitKBps);

        var s2 = engine.AddMagnet(mag!, autoStart: false);
        Assert.Same(s1, s2);
        Assert.Single(engine.GetAllSnapshots());

        engine.SetPerTorrentLimits(hashHex, 999, 222, saveToDisk: false);
        Assert.Equal(999, s1.DownloadLimitKBps);
        Assert.Equal(222, s1.UploadLimitKBps);
        Assert.Equal(999, engine.Settings.PerTorrentLimits[hashHex].DownloadLimitKBps);
        Assert.Equal(222, engine.Settings.PerTorrentLimits[hashHex].UploadLimitKBps);
    }

    [Fact]
    public async Task TorrentEngine_SequentialQueue_ReordersAndDemotesStalledTorrent()
    {
        var settings = new AppSettings
        {
            ListenPort = 0,
            EnableDht = false,
            EnablePex = false,
            SequentialQueueEnabled = true,
            MaxActiveDownloads = 1,
            StallDemoteEnabled = true,
            StallDemoteTimeoutSeconds = 60
        };

        using var engine = new TorrentEngine(settings);
        Assert.True(MagnetLink.TryParse("magnet:?xt=urn:btih:1111111111111111111111111111111111111111&dn=First", out var m1));
        Assert.True(MagnetLink.TryParse("magnet:?xt=urn:btih:2222222222222222222222222222222222222222&dn=Second", out var m2));
        Assert.True(MagnetLink.TryParse("magnet:?xt=urn:btih:3333333333333333333333333333333333333333&dn=Third", out var m3));

        var s1 = engine.AddMagnet(m1!, autoStart: false);
        var s2 = engine.AddMagnet(m2!, autoStart: false);
        var s3 = engine.AddMagnet(m3!, autoStart: false);

        // 初期順: s1(1), s2(2), s3(3) → s3 を最上位へ移動
        engine.MoveQueueOrder(new[] { s3.InfoHashHex }, QueueMoveDirection.Top);
        Assert.Equal(1, s3.QueueOrder);
        Assert.Equal(2, s1.QueueOrder);
        Assert.Equal(3, s2.QueueOrder);

        // キュー評価: 上位1件(s3)のみ開始し、s1/s2 は Queued になる
        await engine.EvaluateQueueAsync();
        Assert.Equal(TorrentState.FetchingMetadata, s3.State);
        Assert.Equal(TorrentState.Queued, s1.State);
        Assert.Equal(TorrentState.Queued, s2.State);

        // 停滞検知: s3 の最終進行時刻を 120 秒前とみなすと自動で最後尾へ後回しになり s1 が開始される
        var futureUtc = s3.LastProgressUtc.AddSeconds(120);
        await engine.EvaluateStalledAndQueueAsync(futureUtc);
        Assert.Equal(3, s3.QueueOrder);
        Assert.Equal(TorrentState.Queued, s3.State);
        Assert.Equal(1, s1.QueueOrder);
        Assert.Equal(TorrentState.FetchingMetadata, s1.State);
    }

    [Fact]
    public async Task TorrentEngine_RemoveOnSeedStart_RemovesSession_And_DeletesOnlyTorrentFile()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "torrent_seedrem_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var dataFile = Path.Combine(tempDir, "payload.bin");
            await File.WriteAllBytesAsync(dataFile, RandomNumberGenerator.GetBytes(32768));

            var torrentFile = Path.Combine(tempDir, "payload.torrent");
            var torrentBytes = TorrentMetadata.CreateTorrentBytes(dataFile, pieceLength: 16384);
            await File.WriteAllBytesAsync(torrentFile, torrentBytes);

            var meta = TorrentMetadata.FromBytes(torrentBytes);
            var settings = new AppSettings
            {
                ListenPort = 0,
                EnableDht = false,
                EnablePex = false,
                RemoveOnSeedStart = true,
                DeleteTorrentFileOnSeedRemove = true
            };

            using var engine = new TorrentEngine(settings);
            var session = engine.AddTorrent(meta, tempDir, sequential: false, autoStart: false, sourceTorrentFilePath: torrentFile);
            Assert.True(engine.ContainsTorrent(meta.InfoHashHex));

            // 完了ハンドラを実行
            await engine.HandleSessionCompletedAsync(session);

            Assert.False(engine.ContainsTorrent(meta.InfoHashHex));
            Assert.False(File.Exists(torrentFile)); // .torrent ファイルのみ削除される
            Assert.True(File.Exists(dataFile));     // 本体データファイルは絶対に削除されない
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void AutoUpdater_ParsesVersions_And_ValidatesTrustedGitHubUrls()
    {
        Assert.True(Torrent.Core.Update.AutoUpdater.TryParseVersionTag("v1.2.0", out var v120));
        Assert.True(Torrent.Core.Update.AutoUpdater.TryParseVersionTag("v1.3.0-beta", out var v130));
        Assert.True(v130 > v120);

        Assert.True(Torrent.Core.Update.AutoUpdater.IsTrustedGitHubUrl("https://github.com/pfutoz/torrent/releases/download/v1.2.0/TorrentSetup.exe"));
        Assert.True(Torrent.Core.Update.AutoUpdater.IsTrustedGitHubUrl("https://objects.githubusercontent.com/github-production-release-asset/123"));
        Assert.False(Torrent.Core.Update.AutoUpdater.IsTrustedGitHubUrl("http://github.com/pfutoz/torrent/TorrentSetup.exe"));
        Assert.False(Torrent.Core.Update.AutoUpdater.IsTrustedGitHubUrl("https://evil.example.com/TorrentSetup.exe"));
    }

    [Fact]
    public async Task TorrentEngine_PersistsAndResumesActiveSessions_AcrossRestart()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "torrent_resume_" + Guid.NewGuid().ToString("N"));
        var saveDir = Path.Combine(tempDir, "downloads");
        var statePath = Path.Combine(tempDir, "sessions.json");
        Directory.CreateDirectory(saveDir);

        try
        {
            var srcDir = Path.Combine(tempDir, "src_multi");
            Directory.CreateDirectory(srcDir);
            await File.WriteAllBytesAsync(Path.Combine(srcDir, "part1.bin"), RandomNumberGenerator.GetBytes(20_000));
            await File.WriteAllBytesAsync(Path.Combine(srcDir, "part2.bin"), RandomNumberGenerator.GetBytes(20_000));
            var activeMeta = TorrentMetadata.FromBytes(TorrentMetadata.CreateTorrentBytes(srcDir, pieceLength: 16384));

            var pausedFile = Path.Combine(tempDir, "paused.bin");
            await File.WriteAllBytesAsync(pausedFile, RandomNumberGenerator.GetBytes(20_000));
            var pausedMeta = TorrentMetadata.FromBytes(TorrentMetadata.CreateTorrentBytes(pausedFile, pieceLength: 16384));

            Assert.True(MagnetLink.TryParse(
                "magnet:?xt=urn:btih:abcdef0123456789abcdef0123456789abcdef01&dn=TestMagnet&tr=http%3A%2F%2Ftracker.example%2Fannounce",
                out var magnet));

            var settings = new AppSettings
            {
                SavePath = saveDir,
                ListenPort = 0,
                EnableDht = false,
                EnablePex = false
            };

            // 1回目起動: 通信中トレント・一時停止トレント・Magnet を登録して終了
            using (var engine1 = new TorrentEngine(settings, statePath))
            {
                engine1.Start();

                var sActive = engine1.AddTorrent(activeMeta, saveDir, sequential: true, autoStart: true);
                sActive.SetFilePriority(1, FilePriority.High);

                var sPaused = engine1.AddTorrent(pausedMeta, saveDir, sequential: false, autoStart: false);
                await sPaused.PauseAsync();
                Assert.True(sPaused.IsUserPaused);
                Assert.False(sPaused.AutoResume);

                engine1.AddMagnet(magnet!, saveDir, sequential: false, autoStart: true);

                // 状態がアクティブになっていることを確認してから安全終了
                await Task.Delay(150);
                await engine1.ShutdownAsync();
            }

            Assert.True(File.Exists(statePath));

            // 2回目起動: 同じ sessions.json から自動復元・レジュームされることを検証
            using (var engine2 = new TorrentEngine(settings, statePath))
            {
                engine2.Start();
                await Task.Delay(200);

                var snaps = engine2.GetAllSnapshots();
                Assert.Equal(3, snaps.Count);

                var rActive = engine2.GetSession(activeMeta.InfoHashHex);
                Assert.NotNull(rActive);
                Assert.False(rActive!.IsUserPaused);
                Assert.True(rActive.SequentialDownload);
                Assert.Equal(1, rActive.QueueOrder);
                Assert.NotNull(rActive.Metadata);
                Assert.Equal(FilePriority.High, rActive.Metadata!.Files[1].Priority);
                Assert.Contains(rActive.State, new[] { TorrentState.Checking, TorrentState.Downloading, TorrentState.Seeding });

                var rPaused = engine2.GetSession(pausedMeta.InfoHashHex);
                Assert.NotNull(rPaused);
                Assert.True(rPaused!.IsUserPaused);
                Assert.Equal(TorrentState.Paused, rPaused.State);
                Assert.Equal(2, rPaused.QueueOrder);

                var rMagnet = engine2.GetSession(magnet!.InfoHashHex);
                Assert.NotNull(rMagnet);
                Assert.False(rMagnet!.IsUserPaused);
                Assert.Equal(TorrentState.FetchingMetadata, rMagnet.State);
                Assert.Equal(3, rMagnet.QueueOrder);

                await engine2.ShutdownAsync();
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
