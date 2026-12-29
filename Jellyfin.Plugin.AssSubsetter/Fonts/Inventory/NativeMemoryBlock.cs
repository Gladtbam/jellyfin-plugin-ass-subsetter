using System;
using System.Buffers;
using System.Runtime.InteropServices;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>
/// Zeroed memory outside the managed heap. For a large block the system provides physical memory only where it is
/// written, and gets it back as soon as the block is disposed of. A block nobody disposes of is never freed.
/// </summary>
internal sealed unsafe class NativeMemoryBlock : MemoryManager<byte>
{
    private readonly int _length;
    private byte* _pointer;

    /// <summary>Initializes a new instance of the <see cref="NativeMemoryBlock"/> class.</summary>
    /// <param name="length">The length in bytes.</param>
    internal NativeMemoryBlock(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        _length = length;
        _pointer = (byte*)NativeMemory.AllocZeroed((nuint)Math.Max(length, 1));
    }

    /// <inheritdoc />
    public override Span<byte> GetSpan()
    {
        ObjectDisposedException.ThrowIf(_pointer is null, this);
        return new Span<byte>(_pointer, _length);
    }

    /// <inheritdoc />
    public override MemoryHandle Pin(int elementIndex = 0)
    {
        ObjectDisposedException.ThrowIf(_pointer is null, this);
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)elementIndex, (uint)_length, nameof(elementIndex));
        return new MemoryHandle(_pointer + elementIndex);
    }

    /// <inheritdoc />
    public override void Unpin()
    {
        // The block never moves.
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        NativeMemory.Free(_pointer);
        _pointer = null;
    }
}
