using System;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ZstdSharp.Unsafe;

namespace ZstdSeekable.Tests
{
    /// <summary>
    /// 0.5.1: a resume point's decoder-state snapshot copies zstd's whole entropy-table struct, and zstd leaves
    /// the parts of it a decode never reads uninitialised. The build zeroes them first, so a snapshot holds only
    /// the stream's own state. These tests fill the build decoder's tables with a pattern before it decodes, as
    /// an allocator handing back used memory would, which is what happens in a long-running process.
    /// (Leaving patterned memory behind through zstd's own allocator doesn't work in a test: the next decoder saw
    /// only a page or so of it, presumably because Windows' heap returns a large freed block's middle pages to
    /// the OS, and they come back zeroed.)
    /// </summary>
    [TestClass]
    public class SnapshotMemoryTests
    {
        static readonly byte[] Decompressed = TestData.CompressibleBytes(seed: 80, length: 12 * 1024 * 1024);
        static readonly byte[] Compressed = TestData.StandardZstd(Decompressed);

        static ZstdIndexOptions Options() => new() { TargetSpanBytes = 1024 * 1024 };

        [TestMethod]
        public void Snapshots_HoldNoLeftoverMemory()
        {
            using var index = BuildOnUsedMemory(0xA5);

            var exact = index.Points.Where(p => p.IsExact).ToList();
            Assert.IsTrue(exact.Count >= 5, $"expected several exact points, got {exact.Count}");
            foreach (var point in exact)
            {
                var run = LongestRun(index.LoadExactState(point)!.Entropy, 0xA5);
                Assert.IsTrue(run < 64, $"the snapshot at {point.UncompressedOffset:N0} holds a run of {run:N0} bytes of the memory's earlier contents");
            }
            TestData.AssertSame(Decompressed, ReadAll(index), "a read through the index");
        }

        [TestMethod]
        public void Index_IsTheSame_WhateverTheMemoryHeldBefore()
        {
            var first = Save(BuildOnUsedMemory(0xA5));
            var second = Save(BuildOnUsedMemory(0x5A));

            Assert.IsTrue(first.Length > 0);
            CollectionAssert.AreEqual(first, second, "the same stream and options give the same index file");
        }

        static ZstdIndex BuildOnUsedMemory(byte pattern)
        {
            ZstdIndex.BuildDecoderCreatedForTests = dctx => FillEntropy(dctx, pattern);
            try
            {
                return ZstdIndex.Build(new MemoryStream(Compressed), Options());
            }
            finally
            {
                ZstdIndex.BuildDecoderCreatedForTests = null;
            }
        }

        static unsafe void FillEntropy(IntPtr dctx, byte pattern) =>
            new Span<byte>(&((ZSTD_DCtx_s*)dctx)->entropy, ZstdExactState.EntropyStructSize).Fill(pattern);

        static byte[] Save(ZstdIndex index)
        {
            using (index)
            using (var saved = new MemoryStream())
            {
                index.Save(saved);
                return saved.ToArray();
            }
        }

        static byte[] ReadAll(ZstdIndex index)
        {
            using var stream = new ZstdIndexedStream(new MemoryStream(Compressed), index, leaveOpen: false);
            return TestData.ReadAt(stream, 0, Decompressed.Length);
        }

        static int LongestRun(byte[] bytes, byte value)
        {
            int longest = 0, current = 0;
            foreach (var b in bytes)
            {
                current = b == value ? current + 1 : 0;
                if (current > longest) longest = current;
            }
            return longest;
        }
    }
}
