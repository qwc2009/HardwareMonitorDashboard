using GlassMonitor.Metrics;

namespace GlassMonitor.Services;

/// <summary>固定长度环形历史缓冲（60 个点，1 秒一个 = 最近 60 秒）。</summary>
public sealed class HistoryBuffer
{
    private readonly double[] _values;
    private int _index;
    private int _count;

    public HistoryBuffer(int capacity = 60)
    {
        _values = new double[Math.Max(2, capacity)];
    }

    public int Capacity => _values.Length;
    public int Count => _count;

    public void Add(double value)
    {
        _values[_index] = value;
        _index = (_index + 1) % _values.Length;
        if (_count < _values.Length) _count++;
    }

    /// <summary>按时间顺序返回（最旧 → 最新）。</summary>
    public double[] ToArray()
    {
        var result = new double[_count];
        int start = (_index - _count + _values.Length * 2) % _values.Length;
        for (int i = 0; i < _count; i++)
            result[i] = _values[(start + i) % _values.Length];
        return result;
    }
}

/// <summary>一次采样的完整快照。</summary>
public sealed record MetricsSnapshot(
    double CpuPercent,
    MemoryInfo Memory,
    NetworkInfo Network,
    DiskIoInfo DiskIo,
    DiskSpaceInfo DiskSpace,
    GpuInfo? Gpu,
    BatteryInfo Battery,
    TimeSpan Uptime,
    double[] CpuHistory,
    double[] GpuHistory,
    double[] MemoryHistory);

/// <summary>硬件采样器集合：所有数据都来自真实系统接口。</summary>
public sealed class MonitorService : IDisposable
{
    private readonly CpuSampler _cpu = new();
    private readonly MemorySampler _memory = new();
    private readonly NetworkSampler _network = new();
    private readonly DiskSampler _disk = new();
    private readonly GpuSampler _gpu = new();
    private readonly LatencyProbe _latency = new();

    private readonly HistoryBuffer _cpuHistory = new(60);
    private readonly HistoryBuffer _gpuHistory = new(60);
    private readonly HistoryBuffer _memoryHistory = new(60);

    public GpuSampler Gpu => _gpu;
    public DiskSampler Disk => _disk;
    public bool GpuAvailable => _gpu.IsAvailable;
    public bool DiskIoAvailable => _disk.IsReady;

    /// <summary>线程池调用，不要在 UI 线程直接调。</summary>
    public MetricsSnapshot Take()
    {
        double cpu = _cpu.Sample();
        var memory = _memory.Sample();
        var network = _network.Sample();
        var diskIo = _disk.Sample();
        var diskSpace = DiskSampler.Space();
        var gpu = _gpu.TrySample();

        _cpuHistory.Add(cpu);
        _memoryHistory.Add(memory.Percent);
        if (gpu is not null) _gpuHistory.Add(gpu.Value.Utilization);

        return new MetricsSnapshot(
            cpu, memory, network, diskIo, diskSpace, gpu,
            PowerSampler.Battery(), SystemInfoProvider.Uptime(),
            _cpuHistory.ToArray(), _gpuHistory.ToArray(), _memoryHistory.ToArray());
    }

    public Task<int?> ProbeLatencyAsync() => _latency.ProbeAsync();

    public void Dispose()
    {
        _disk.Dispose();
        _gpu.Dispose();
    }
}
