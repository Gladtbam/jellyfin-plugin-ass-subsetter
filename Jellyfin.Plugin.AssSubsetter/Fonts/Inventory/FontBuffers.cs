using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>Lends arrays for whole font files, so that a scan fills a few of them again and again.</summary>
/// <remarks>
/// An array of its own for every file is garbage as soon as the file is inspected, but the runtime collects arrays this
/// large late: several hundred megabytes of them can pile up first. There are never more arrays than there were loans at
/// once, and they go with the scan that made them.
/// </remarks>
internal sealed class FontBuffers
{
    private readonly Lock _gate = new();
    private readonly List<byte[]> _free = [];

    /// <summary>Lends an array for one font file.</summary>
    /// <param name="length">The length of the file.</param>
    /// <returns>The loan, which the caller disposes. Its bytes are whatever the array held before.</returns>
    internal Loan Rent(int length)
    {
        lock (_gate)
        {
            // The smallest array that is large enough, or else the smallest one makes way for one that is.
            var array = _free.Where(free => free.Length >= length).MinBy(free => free.Length) ?? _free.MinBy(free => free.Length);
            if (array is not null)
            {
                _free.Remove(array);
            }

            return new Loan(this, array?.Length >= length ? array : GC.AllocateUninitializedArray<byte>(length), length);
        }
    }

    private void Return(byte[] array)
    {
        lock (_gate)
        {
            _free.Add(array);
        }
    }

    /// <summary>An array lent for one font file until everyone who holds the loan has disposed of it.</summary>
    /// <param name="owner">Where the array goes back to.</param>
    /// <param name="array">The array.</param>
    /// <param name="length">The length of the file.</param>
    internal sealed class Loan(FontBuffers owner, byte[] array, int length) : IDisposable
    {
        private int _holders = 1;

        /// <summary>Gets the array, which can be longer than the file.</summary>
        internal byte[] Array => array;

        /// <summary>Gets the part of the array for the file.</summary>
        internal Memory<byte> Memory => array.AsMemory(0, length);

        /// <summary>Adds a holder, who disposes of the loan as well.</summary>
        /// <returns>The same loan.</returns>
        internal Loan Hold()
        {
            Interlocked.Increment(ref _holders);
            return this;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (Interlocked.Decrement(ref _holders) == 0)
            {
                owner.Return(array);
            }
        }
    }
}
