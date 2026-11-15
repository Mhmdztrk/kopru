using NAudio.Wave;

// Ağdan düzensiz gelen sesi çıkışın sabit hızına uyarlar.
// Boşalınca hedef doluluğa kadar sessizlik verir, fazla dolunca eski sesi atıp gecikmeyi sıfırlar.
sealed class JitterBuffer : IWaveProvider
{
    readonly Lock _gate = new();
    readonly byte[] _ring;
    readonly int _target;
    readonly int _limit;
    int _head;
    int _count;
    bool _primed;

    public JitterBuffer(int sampleRate, TimeSpan target, TimeSpan limit)
    {
        WaveFormat = new WaveFormat(sampleRate, 16, 1);
        _target = (int)(sampleRate * target.TotalSeconds) * 2;
        _limit = (int)(sampleRate * limit.TotalSeconds) * 2;
        _ring = new byte[_limit * 2];
    }

    public WaveFormat WaveFormat { get; }

    public void Write(ReadOnlySpan<byte> pcm)
    {
        pcm = pcm[..(pcm.Length & ~1)];
        if (pcm.Length > _ring.Length)
            pcm = pcm[^_ring.Length..];

        lock (_gate)
        {
            var total = _count + pcm.Length;
            if (total > _limit)
            {
                var drop = Math.Min(_count, total - _target);
                _head = (_head + drop) % _ring.Length;
                _count -= drop;
            }

            var tail = (_head + _count) % _ring.Length;
            var first = Math.Min(pcm.Length, _ring.Length - tail);
            pcm[..first].CopyTo(_ring.AsSpan(tail));
            pcm[first..].CopyTo(_ring);
            _count += pcm.Length;
        }
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        var output = buffer.AsSpan(offset, count);
        lock (_gate)
        {
            if (!_primed && _count >= _target)
                _primed = true;

            var take = _primed ? Math.Min(count, _count) : 0;
            var first = Math.Min(take, _ring.Length - _head);
            _ring.AsSpan(_head, first).CopyTo(output);
            _ring.AsSpan(0, take - first).CopyTo(output[first..]);
            _head = (_head + take) % _ring.Length;
            _count -= take;
            output[take..].Clear();

            if (_count == 0)
                _primed = false;
        }
        return count;
    }
}
