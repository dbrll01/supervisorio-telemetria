namespace Telemetria.Core.Buffers;

/// <summary>
/// Buffer circular de capacidade fixa — janela deslizante da tela (§4, §8.2).
/// Sobrescreve os itens mais antigos quando cheio. Pertence à thread da UI.
/// </summary>
public sealed class RingBuffer<T> where T : unmanaged
{
    private readonly T[] _data;
    private int _head; // próxima posição de escrita
    private int _count;

    public RingBuffer(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _data = new T[capacity];
    }

    public int Capacity => _data.Length;
    public int Count => _count;

    public void Add(T item)
    {
        _data[_head] = item;
        _head = (_head + 1) % _data.Length;
        if (_count < _data.Length) _count++;
    }

    public void AddRange(ReadOnlySpan<T> items)
    {
        // Se o bloco é maior que a capacidade, só os últimos itens sobrevivem.
        if (items.Length >= _data.Length)
        {
            items[^_data.Length..].CopyTo(_data);
            _head = 0;
            _count = _data.Length;
            return;
        }

        int first = Math.Min(items.Length, _data.Length - _head);
        items[..first].CopyTo(_data.AsSpan(_head));
        items[first..].CopyTo(_data);
        _head = (_head + items.Length) % _data.Length;
        _count = Math.Min(_count + items.Length, _data.Length);
    }

    /// <summary>Item mais recente.</summary>
    public T Last => _count == 0
        ? throw new InvalidOperationException("Buffer vazio.")
        : _data[(_head - 1 + _data.Length) % _data.Length];

    /// <summary>
    /// Copia os <paramref name="n"/> itens mais recentes, em ordem cronológica,
    /// para <paramref name="dest"/>. Retorna quantos foram copiados.
    /// </summary>
    public int CopyLatest(int n, Span<T> dest)
    {
        n = Math.Min(Math.Min(n, _count), dest.Length);
        if (n == 0) return 0;

        int start = (_head - n + _data.Length) % _data.Length;
        int first = Math.Min(n, _data.Length - start);
        _data.AsSpan(start, first).CopyTo(dest);
        _data.AsSpan(0, n - first).CopyTo(dest[first..]);
        return n;
    }

    public void Clear()
    {
        _head = 0;
        _count = 0;
    }
}
