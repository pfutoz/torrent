using System.Net;
using System.Security.Cryptography;
using Torrent.Core.Config;
using Torrent.Core.Engine;
using Torrent.Core.Protocol;
using Xunit;

namespace Torrent.Core.Tests;

public class EndToEndTransferTests
{
    [Fact]
    public async Task MultiFileTorrent_TransfersOverMseForcedEncryption_WithExactSha256Match()
    {
        var rootTemp = Path.Combine(Path.GetTempPath(), "torrent_e2e_" + Guid.NewGuid().ToString("N"));
        var seedParent = Path.Combine(rootTemp, "seed");
        var seedDir = Path.Combine(seedParent, "bundle");
        var leechDir = Path.Combine(rootTemp, "leech");
        Directory.CreateDirectory(seedDir);
        Directory.CreateDirectory(Path.Combine(seedDir, "sub"));
        Directory.CreateDirectory(leechDir);

        try
        {
            // Create 3 multi-file payloads crossing 32KB piece boundaries (~180 KB total)
            var files = new (string Rel, int Size)[]
            {
                ("alpha.bin", 71_000),
                (Path.Combine("sub", "beta.bin"), 64_500),
                ("gamma.bin", 48_123)
            };

            var expectedHashes = new Dictionary<string, byte[]>();
            foreach (var (rel, size) in files)
            {
                var data = RandomNumberGenerator.GetBytes(size);
                var full = Path.Combine(seedDir, rel);
                await File.WriteAllBytesAsync(full, data);
                expectedHashes[rel] = SHA256.HashData(data);
            }

            var torrentBytes = TorrentMetadata.CreateTorrentBytes(seedDir, pieceLength: 32768);
            var metaSeed = TorrentMetadata.FromBytes(torrentBytes);
            var metaLeech = TorrentMetadata.FromBytes(torrentBytes);

            var seederSettings = new AppSettings
            {
                SavePath = seedParent,
                ListenPort = 0, // Ephemeral port
                EncryptionMode = EncryptionMode.Forced,
                AnonymousMode = true,
                EnableDht = false,
                EnablePex = false,
                DiskCacheSizeMb = 16
            };

            var leecherSettings = new AppSettings
            {
                SavePath = leechDir,
                ListenPort = 0,
                EncryptionMode = EncryptionMode.Forced,
                AnonymousMode = true,
                EnableDht = false,
                EnablePex = false,
                DiskCacheSizeMb = 16
            };

            using var seeder = new TorrentEngine(seederSettings);
            using var leecher = new TorrentEngine(leecherSettings);

            seeder.Start();
            leecher.Start();

            Assert.True(seeder.ListenPort > 0);

            var seedSession = seeder.AddTorrent(metaSeed, seedParent, sequential: false, autoStart: true);
            // Wait for seeder hash-check to reach Seeding state
            var checkDeadline = DateTime.UtcNow.AddSeconds(10);
            while (seedSession.State != TorrentState.Seeding && DateTime.UtcNow < checkDeadline)
                await Task.Delay(50);
            Assert.Equal(TorrentState.Seeding, seedSession.State);

            var leechSession = leecher.AddTorrent(metaLeech, leechDir, sequential: false, autoStart: true);
            leechSession.AddDiscoveredPeer(new IPEndPoint(IPAddress.Loopback, seeder.ListenPort));

            // Wait for leecher to complete all pieces over MSE Forced encryption
            bool sawEncryptedPeer = false;
            var dlDeadline = DateTime.UtcNow.AddSeconds(20);
            while (leechSession.State != TorrentState.Seeding && DateTime.UtcNow < dlDeadline)
            {
                var snap = leechSession.GetSnapshot(includeDetails: true);
                if (snap.Peers.Any(p => p.IsEncrypted))
                    sawEncryptedPeer = true;
                await Task.Delay(100);
            }

            Assert.Equal(TorrentState.Seeding, leechSession.State);
            Assert.True(sawEncryptedPeer, "Expected MSE encrypted peer connection during transfer.");

            // Flush caches before verifying files on disk
            await leecher.ShutdownAsync();
            await seeder.ShutdownAsync();

            foreach (var (rel, _) in files)
            {
                var downloadedPath = Path.Combine(leechDir, "bundle", rel);
                Assert.True(File.Exists(downloadedPath), $"Missing downloaded file: {downloadedPath}");
                var actualHash = SHA256.HashData(await File.ReadAllBytesAsync(downloadedPath));
                Assert.Equal(expectedHashes[rel], actualHash);
            }
        }
        finally
        {
            try { Directory.Delete(rootTemp, recursive: true); } catch { }
        }
    }
}
