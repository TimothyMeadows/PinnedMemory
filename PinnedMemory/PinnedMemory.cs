using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading;

namespace PinnedMemory;

public sealed class PinnedMemory<T> : IDisposable where T : struct
{
    private static readonly OSPlatform AndroidPlatform = OSPlatform.Create("ANDROID");
    private static readonly OSPlatform IosPlatform = OSPlatform.Create("IOS");

    private static readonly IReadOnlyDictionary<Type, int> s_types = new Dictionary<Type, int>
    {
        { typeof(sbyte), sizeof(sbyte) },
        { typeof(byte), sizeof(byte) },
        { typeof(char), sizeof(char) },
        { typeof(short), sizeof(short) },
        { typeof(ushort), sizeof(ushort) },
        { typeof(int), sizeof(int) },
        { typeof(uint), sizeof(uint) },
        { typeof(long), sizeof(long) },
        { typeof(ulong), sizeof(ulong) },
        { typeof(float), sizeof(float) },
        { typeof(double), sizeof(double) },
        { typeof(decimal), sizeof(decimal) },
        { typeof(bool), sizeof(bool) }
    };

    public static IReadOnlyDictionary<Type, int> Types => s_types;

    private GCHandle _handle;
    private readonly T[] _buffer;
    private readonly ArrayPool<T> _pool;
    private readonly int _size;
    private readonly bool _locked;
    private readonly MemoryBase _memory;
    private int _disposed;

    public T this[int i]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            ThrowIfDisposed();
            return _buffer[i];
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set
        {
            ThrowIfDisposed();
            _buffer[i] = value;
        }
    }

    public int Length { get; }

    public PinnedMemory(T[] value, bool zero = true, bool locked = true, SystemType type = SystemType.Unknown)
        : this((value ?? throw new ArgumentNullException(nameof(value))).AsSpan(), zero, locked, type)
    {
    }

    private PinnedMemory(ReadOnlySpan<T> value, bool zero, bool locked, SystemType type)
        : this(value, zero, locked, () => CreateMemory(type, RuntimeInformation.IsOSPlatform), ArrayPool<T>.Shared)
    {
    }

    internal PinnedMemory(ReadOnlySpan<T> value, bool zero, bool locked, Func<MemoryBase> createMemory, ArrayPool<T> pool)
    {
        if (!Types.TryGetValue(typeof(T), out _size))
        {
            throw new ArrayTypeMismatchException(
                $"{nameof(T)} is not a supported pinned memory type. Supported types are: {string.Join(", ", Types.Keys.Select(t => t.Name))}");
        }

        Length = value.Length;
        _memory = createMemory();
        _pool = pool;
        _buffer = pool.Rent(Length);
        GCHandle handle = default;
        var pagesLocked = false;
        try
        {
            // The backing array is observable through Read(). Clear the full rental,
            // including the unused tail, before copying logical elements.
            _buffer.AsSpan().Clear();
            handle = GCHandle.Alloc(_buffer, GCHandleType.Pinned);
            if (locked && Length != 0)
            {
                pagesLocked = _memory.Lock(handle.AddrOfPinnedObject(), ByteLength) is null;
            }

            if (!zero)
            {
                value.CopyTo(_buffer);
            }

            _locked = pagesLocked;
            _handle = handle;
        }
        catch
        {
            ReleaseBuffer(ref handle, pagesLocked);
            throw;
        }
    }

    private UIntPtr ByteLength => (nuint)(uint)_size * (nuint)(uint)Length;

    internal static SystemType ResolveSystemType(SystemType type, Func<OSPlatform, bool> isOsPlatform)
    {
        if (type != SystemType.Unknown)
            return type;

        if (isOsPlatform(OSPlatform.Windows))
            return SystemType.Windows;
        if (isOsPlatform(OSPlatform.Linux))
            return SystemType.Linux;
        if (isOsPlatform(OSPlatform.OSX))
            return SystemType.Osx;
        if (isOsPlatform(AndroidPlatform))
            return SystemType.Android;
        if (isOsPlatform(IosPlatform))
            return SystemType.Ios;

        return SystemType.Unknown;
    }

    internal static MemoryBase CreateMemory(SystemType type, Func<OSPlatform, bool> isOsPlatform)
    {
        var resolvedType = ResolveSystemType(type, isOsPlatform);
        return resolvedType switch
        {
            SystemType.Windows => new WindowsMemory(),
            SystemType.Linux => new LinuxMemory(),
            SystemType.Osx => new OsxMemory(),
            SystemType.Android => new AndroidMemory(),
            SystemType.Ios => new IosMemory(),
            _ => throw new NotSupportedException("No pinned memory support for current operating system")
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T[] Read()
    {
        ThrowIfDisposed();
        return _buffer;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T Read(int index)
    {
        ThrowIfDisposed();
        return _buffer[index];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(int index, T value)
    {
        ThrowIfDisposed();
        _buffer[index] = value;
    }

    public PinnedMemory<T> Clone()
    {
        ThrowIfDisposed();

        var clone = new PinnedMemory<T>(_buffer.AsSpan(0, Length), zero: false, locked: true, type: SystemType.Unknown);
        GC.KeepAlive(this);
        return clone;
    }

    public T[] ToArray()
    {
        ThrowIfDisposed();
        return _buffer;
    }

    public override string ToString() => throw new SecurityException("Can't be expressed as String.");

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    ~PinnedMemory()
    {
        Dispose(disposing: false);
    }

    private void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && _handle.IsAllocated)
        {
            ReleaseBuffer(ref _handle, _locked);
        }
    }

    private void ReleaseBuffer(ref GCHandle handle, bool pagesLocked)
    {
        try
        {
            _buffer.AsSpan().Clear();
            if (pagesLocked)
            {
                _memory.Unlock(handle.AddrOfPinnedObject(), ByteLength);
            }
        }
        finally
        {
            if (handle.IsAllocated)
            {
                handle.Free();
            }
            _pool.Return(_buffer, clearArray: true);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }
}
