using System.Buffers;
using Xunit;

namespace PinnedMemory.Tests;

public class BufferLifetimeTests
{
    [Theory]
    [InlineData(32)]
    [InlineData(1632)]
    [InlineData(2400)]
    [InlineData(3168)]
    public void CloneCopiesLogicalElementsAndOwnsItsStorage(int length)
    {
        var source = Enumerable.Range(0, length).Select(index => (byte)(index % 251 + 1)).ToArray();
        using var original = new PinnedMemory<byte>(source, zero: false, locked: false);
        var originalBacking = original.Read();
        if (originalBacking.Length > length)
        {
            originalBacking.AsSpan(length).Fill(0xff);
        }

        using var clone = original.Clone();
        var cloneBacking = clone.Read();
        Assert.NotSame(originalBacking, cloneBacking);
        Assert.Equal(length, clone.Length);
        Assert.Equal(source, cloneBacking.AsSpan(0, length).ToArray());
        Assert.All(cloneBacking.Skip(length), value => Assert.Equal((byte)0, value));

        original.Dispose();
        Assert.Equal(source, cloneBacking.AsSpan(0, length).ToArray());
        clone.Dispose();
        Assert.All(cloneBacking, value => Assert.Equal((byte)0, value));
    }

    [Fact]
    public void FailedLockAcquisitionReturnsClearedRental()
    {
        var pool = new RecordingPool();
        var failure = new InvalidOperationException("Injected lock acquisition failure.");
        var memory = new MemoryBase((_, _) => { }, (_, _) =>
        {
            Assert.All(pool.Buffer, value => Assert.Equal((byte)0, value));
            Array.Fill(pool.Buffer, (byte)0xc5);
            throw failure;
        }, (_, _) => throw new InvalidOperationException("An unacquired lock should not be released."));

        var caught = Assert.Throws<InvalidOperationException>(() =>
            new PinnedMemory<byte>(new byte[] { 1, 2, 3 }, zero: false, locked: true, () => memory, pool));
        Assert.Same(failure, caught);
        Assert.Equal(1, pool.ReturnCount);
        Assert.All(pool.Buffer, value => Assert.Equal((byte)0, value));
    }

    private sealed class RecordingPool : ArrayPool<byte>
    {
        public byte[] Buffer { get; } = Enumerable.Repeat((byte)0xff, 16).ToArray();
        public int ReturnCount { get; private set; }

        public override byte[] Rent(int minimumLength) => Buffer;

        public override void Return(byte[] array, bool clearArray = false)
        {
            Assert.Same(Buffer, array);
            // Confirm our caller cleared the data before handing it back to the pool.
            Assert.All(array, value => Assert.Equal((byte)0, value));
            ReturnCount++;
        }
    }
}
