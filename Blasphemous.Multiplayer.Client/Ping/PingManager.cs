using Blasphemous.ModdingAPI;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Ping;

public class PingManager
{
    private readonly float[] _samples = new float[10];
    private int _count, _index;
    private float _nextPing, _nextWarning;
    public ushort AveragePing { get; private set; }

    internal void Reset()
    {
        _count = _index = 0;
        _nextPing = _nextWarning = 0;
        AveragePing = 0;
    }

    public void ReceivePing(float time)
    {
        float now = Time.realtimeSinceStartup;
        float elapsed = now - time;
        if (elapsed < 0f || float.IsNaN(elapsed) || float.IsInfinity(elapsed)) return;
        _samples[_index] = elapsed * 1000f;
        _index = (_index + 1) % _samples.Length;
        if (_count < _samples.Length) _count++;
        float sum = 0;
        for (int i = 0; i < _count; ++i) sum += _samples[i];
        AveragePing = (ushort)Mathf.Clamp(sum / _count, 0f, ushort.MaxValue);
        if (elapsed >= 0.5f && now >= _nextWarning)
        {
            _nextWarning = now + 5f;
            ModLog.Warn($"[CoopPing] rtt={elapsed * 1000f:0}ms avg={AveragePing}ms frame={Time.unscaledDeltaTime * 1000f:0}ms");
        }
    }

    public void OnUpdate()
    {
        float now = Time.realtimeSinceStartup;
        if (!Main.Multiplayer.NetworkManager.IsConnected || now < _nextPing) return;
        _nextPing = now + 1f;
        Main.Multiplayer.NetworkManager.SendPing(now, AveragePing);
    }
}
