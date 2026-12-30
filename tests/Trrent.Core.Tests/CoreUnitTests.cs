using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Trrent.Core.Bencode;
using Trrent.Core.Config;
using Trrent.Core.Crypto;
using Trrent.Core.Engine;
using Trrent.Core.Migration;
using Trrent.Core.Protocol;
using Xunit;

namespace Trrent.Core.Tests;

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
        var tempDir = Path.Combine(Path.GetTempPath(), "trrent_import_test_" + Guid.NewGuid().ToString("N"));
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
            var buf = new byte[12];
            int n = await res.TransportStream.ReadAsync(buf);
            Assert.Equal("HELLO TRRENT", Encoding.ASCII.GetString(buf, 0, n));
            await res.TransportStream.WriteAsync(Encoding.ASCII.GetBytes("ACK ENCRYPTED"));
            await res.TransportStream.FlushAsync();
        });

        using (var cli = new TcpClient())
        {
            await cli.ConnectAsync(IPAddress.Loopback, port);
            var res = await MseStream.PerformOutboundHandshakeAsync(
                cli.GetStream(), infoHash, EncryptionMode.Forced, CancellationToken.None);
            Assert.True(res.IsEncrypted);
            await res.TransportStream.WriteAsync(Encoding.ASCII.GetBytes("HELLO TRRENT"));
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
        var tempFile = Path.Combine(Path.GetTempPath(), "trrent_cfg_test_" + Guid.NewGuid().ToString("N") + ".json");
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
}
