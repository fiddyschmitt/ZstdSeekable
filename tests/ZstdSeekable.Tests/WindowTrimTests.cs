using System;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ZstdSharp.Unsafe;

namespace ZstdSeekable.Tests
{
    /// <summary>
    /// 0.5.0: a mid-frame resume point stores the shortest of its window's candidate trims that a shadow
    /// decoder proves sufficient (it reproduces the next window's worth of output), else the full window.
    /// </summary>
    [TestClass]
    public class WindowTrimTests
    {
        const int Window = 2 * 1024 * 1024;

        //spans longer than the window, as in real use (64 MiB spans, a 2 MiB window): a trial needs a window's
        //worth of output to prove itself before the next point is due
        static ZstdIndexOptions Options(bool trim) => new()
        {
            TargetSpanBytes = 3 * 1024 * 1024,
            VerifiedSampleSpans = int.MaxValue,
            WindowTrimCandidates = trim ? [0, 256 * 1024, 1024 * 1024] : [],
        };

        //Multithreaded zstd, as Clonezilla's "zstd -T0 -3" writes: each job starts with matches that reach back
        //at most the job overlap (256 KiB here), and resume points land on job starts.
        [TestMethod]
        public void MultithreadedStream_StoresShortWindows_AndReadsTheSame()
        {
            var data = TestData.CompressibleBytes(seed: 70, length: 30 * 1024 * 1024);
            var compressed = Compress(data, level: 3, workers: 4, jobSize: 1024 * 1024);

            using var trimmed = ZstdIndex.Build(new MemoryStream(compressed), Options(trim: true));
            using var full = ZstdIndex.Build(new MemoryStream(compressed), Options(trim: false));

            var mid = trimmed.Points.Where(p => !p.IsFrameStart).ToList();
            Assert.IsTrue(mid.Count >= 5, $"expected several mid-frame points, got {mid.Count}");
            CollectionAssert.AreEqual(full.Points.Select(p => p.UncompressedOffset).ToList(), trimmed.Points.Select(p => p.UncompressedOffset).ToList(), "the same points");

            var trimmedLengths = mid.Select(p => trimmed.LoadWindow(p).Length).ToList();
            var fullLengths = full.Points.Where(p => !p.IsFrameStart).Select(p => full.LoadWindow(p).Length).ToList();
            Assert.IsTrue(fullLengths.All(length => length == Window), "untrimmed, every mid-frame point stores the whole window");
            Assert.IsTrue(trimmedLengths.All(length => length <= 256 * 1024),
                $"every point is on a job start, so 256 KiB at most suffices; stored: {string.Join(", ", trimmedLengths)}");

            AssertReadsMatch(compressed, trimmed, data);
        }

        //Data that repeats every 1.5 MiB: its matches reach back further than any candidate, so nothing is trimmed.
        [TestMethod]
        public void FarReachingMatches_KeepTheWholeWindow()
        {
            var period = TestData.RandomBytes(seed: 71, length: 1536 * 1024);
            var data = TestData.Concat(Enumerable.Repeat(period, 8).ToArray());
            var compressed = Compress(data, level: 19, workers: 0, jobSize: 0);

            using var trimmed = ZstdIndex.Build(new MemoryStream(compressed), Options(trim: true));
            using var full = ZstdIndex.Build(new MemoryStream(compressed), Options(trim: false));

            var mid = trimmed.Points.Where(p => !p.IsFrameStart).ToList();
            Assert.IsTrue(mid.Count >= 2, $"expected mid-frame points, got {mid.Count}");
            CollectionAssert.AreEqual(
                full.Points.Where(p => !p.IsFrameStart).Select(p => full.LoadWindow(p).Length).ToList(),
                mid.Select(p => trimmed.LoadWindow(p).Length).ToList(),
                "every point keeps the window a full build stores");

            AssertReadsMatch(compressed, trimmed, data);
        }

        //A build interrupted after a trimmed point resumes from it. The output before the trimmed window is
        //unknown then, so later snapshots must not include it; the finished index matches an uninterrupted build.
        [TestMethod]
        public void ResumedFromATrimmedPoint_MatchesAnUninterruptedBuild()
        {
            var data = TestData.CompressibleBytes(seed: 72, length: 30 * 1024 * 1024);
            var compressed = Compress(data, level: 3, workers: 4, jobSize: 1024 * 1024);
            var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"zstdseekable_trim_{Guid.NewGuid():N}")).FullName;
            try
            {
                using var reference = ZstdIndex.LoadOrBuild(new MemoryStream(compressed), Path.Combine(dir, "reference.zsi"), Options(trim: true));

                //interrupted halfway through the compressed source, then resumed
                var interruptedPath = Path.Combine(dir, "interrupted.zsi");
                Assert.ThrowsException<IOException>(() =>
                    ZstdIndex.LoadOrBuild(new FailingStream(new MemoryStream(compressed), compressed.Length / 2), interruptedPath, Options(trim: true)));
                using var resumed = ZstdIndex.LoadOrBuild(new MemoryStream(compressed), interruptedPath, Options(trim: true));

                CollectionAssert.AreEqual(
                    reference.Points.Select(p => (p.UncompressedOffset, reference.LoadWindow(p).Length)).ToList(),
                    resumed.Points.Select(p => (p.UncompressedOffset, resumed.LoadWindow(p).Length)).ToList(),
                    "the same points, with the same windows");
                Assert.IsTrue(resumed.Points.Any(p => !p.IsFrameStart && resumed.LoadWindow(p).Length < Window), "trimmed points");
                AssertReadsMatch(compressed, resumed, data);
            }
            finally
            {
                Directory.Delete(dir, recursive: true);
            }
        }

        static byte[] Compress(byte[] data, int level, int workers, int jobSize)
        {
            using var compressor = new ZstdSharp.Compressor(level);
            compressor.SetParameter(ZSTD_cParameter.ZSTD_c_windowLog, 21);
            if (workers > 0)
            {
                compressor.SetParameter(ZSTD_cParameter.ZSTD_c_nbWorkers, workers);
                compressor.SetParameter(ZSTD_cParameter.ZSTD_c_jobSize, jobSize);
            }
            return compressor.Wrap(data).ToArray();
        }

        //reads starting at, just after and just before every point, then a sweep of random reads
        static void AssertReadsMatch(byte[] compressed, ZstdIndex index, byte[] data)
        {
            using var stream = new ZstdIndexedStream(new MemoryStream(compressed), index, leaveOpen: false);
            foreach (var point in index.Points)
            {
                foreach (var offset in new[] { point.UncompressedOffset, point.UncompressedOffset + 1, Math.Max(0, point.UncompressedOffset - 70_000) })
                {
                    if (offset >= data.Length) continue;
                    var count = (int)Math.Min(300_000, data.Length - offset);
                    TestData.AssertSame(TestData.Slice(data, offset, count), TestData.ReadAt(stream, offset, count), $"read at {offset:N0}");
                }
            }
            var random = new Random(73);
            for (var i = 0; i < 40; i++)
            {
                var offset = (long)(random.NextDouble() * (data.Length - 1));
                var count = (int)Math.Min(1 + random.Next(2_000_000), data.Length - offset);
                TestData.AssertSame(TestData.Slice(data, offset, count), TestData.ReadAt(stream, offset, count), $"random read at {offset:N0}");
            }
        }
    }
}
