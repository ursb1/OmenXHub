// FanControlCore.cs - 风扇控制核心算法（无硬件/无 WPF 依赖，供生产与模拟测试共用）
// 约束：本文件不得引用 ConfigService / HardwareService / OmenHardware，保证测试可独立编译。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace OmenSuperHub.Services {
  /// <summary>单调毫秒时钟。Environment.TickCount 在 net481 会回绕，Stopwatch 不受系统时间调整影响。</summary>
  internal static class MonotonicClock {
    public static long NowMs {
      get { return (long)(Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency); }
    }
  }

  internal static class FanCurveMath {
    /// <summary>温度→RPM 线性插值。fanIndex 超出列表长度时取最后一列（第三扇只有一列）。</summary>
    public static int InterpolateRpm(Dictionary<float, List<int>> map, int fanIndex, float temperature) {
      if (map == null || map.Count == 0) return 0;
      if (float.IsNaN(temperature) || float.IsInfinity(temperature)) return 0;
      float lowerBound = float.MinValue, upperBound = float.MaxValue;
      foreach (float t in map.Keys) {
        if (t <= temperature && t > lowerBound) lowerBound = t;
        if (t > temperature && t < upperBound) upperBound = t;
      }
      if (lowerBound == float.MinValue) lowerBound = upperBound;
      if (upperBound == float.MaxValue) upperBound = lowerBound;
      if (lowerBound == float.MaxValue) return 0;
      if (lowerBound == upperBound) return ValueAt(map[lowerBound], fanIndex);
      float lowerSpeed = ValueAt(map[lowerBound], fanIndex);
      float upperSpeed = ValueAt(map[upperBound], fanIndex);
      return (int)(lowerSpeed + (upperSpeed - lowerSpeed) * (temperature - lowerBound) / (upperBound - lowerBound));
    }

    /// <summary>有序曲线点插值（保护曲线用，不依赖运行时查表）。</summary>
    public static int InterpolatePoints(List<(float temp, int rpm)> points, float temperature) {
      if (points == null || points.Count == 0) return 0;
      if (float.IsNaN(temperature) || float.IsInfinity(temperature)) return 0;
      var sorted = points.OrderBy(p => p.temp).ToList();
      var lower = sorted[0];
      var upper = sorted[sorted.Count - 1];
      for (int i = 0; i < sorted.Count; i++) {
        if (sorted[i].temp <= temperature) lower = sorted[i];
        if (sorted[i].temp > temperature) { upper = sorted[i]; break; }
      }
      if (lower.temp == upper.temp) return lower.rpm;
      return (int)(lower.rpm + (upper.rpm - lower.rpm) * (temperature - lower.temp) / (upper.temp - lower.temp));
    }

    static int ValueAt(List<int> values, int index) {
      if (values == null || values.Count == 0) return 0;
      if (index < 0) index = 0;
      if (index >= values.Count) index = values.Count - 1;
      return values[index];
    }
  }

  internal sealed class SmartFanSettings {
    public float AlphaUp = 0.3f;
    public float AlphaDown = 0.15f;
    public float IdleAlpha = 0.1f;
    public bool Idle = false;
    public float Hysteresis = 0.5f;
    public int StepDownRpmPerSecond = 500;
    // 单拍最多承认的降温窗口；休眠/时钟跳变后不得积攒降速额度。
    public double MaxStepDownSeconds = 2.0;
  }

  internal sealed class SmartFanChannelState {
    public bool Initialized;
    public float SmoothedTemp;
    public float AcceptedTemp;
    public int AcceptedRpm;
    public int OutputRpm;
    public int LastTargetRpm;
  }

  /// <summary>
  /// 智能调速：每扇独立 EMA + 迟滞参考点 + 降速限率。两扇共享一次 BeginTick 计算的 dt。
  /// 迟滞比较“当前平滑温度 vs 上次接受目标时的温度”，参考点只在接受新目标时移动。
  /// </summary>
  internal sealed class SmartFanController {
    const int FanCount = 2;
    readonly object _sync = new object();
    readonly SmartFanChannelState[] _fans = new SmartFanChannelState[FanCount];
    long _lastTickMs = -1;
    double _dtSeconds;

    public SmartFanController() {
      for (int i = 0; i < FanCount; i++) _fans[i] = new SmartFanChannelState();
    }

    public void Reset() {
      lock (_sync) {
        for (int i = 0; i < FanCount; i++) {
          _fans[i].Initialized = false;
          _fans[i].SmoothedTemp = 0;
          _fans[i].AcceptedTemp = 0;
          _fans[i].AcceptedRpm = 0;
          _fans[i].OutputRpm = 0;
          _fans[i].LastTargetRpm = 0;
        }
        _lastTickMs = -1;
        _dtSeconds = 0;
      }
    }

    /// <summary>每轮定时器只调用一次；两扇共用同一 dt。首次调用 dt=0，确保零间隔不降速。</summary>
    public void BeginTick(long monotonicMs, double maxStepDownSeconds) {
      lock (_sync) {
        if (_lastTickMs < 0 || monotonicMs < _lastTickMs) {
          _dtSeconds = 0;
        } else {
          double dt = (monotonicMs - _lastTickMs) / 1000.0;
          if (dt < 0) dt = 0;
          if (dt > maxStepDownSeconds) dt = maxStepDownSeconds;
          _dtSeconds = dt;
        }
        _lastTickMs = monotonicMs;
      }
    }

    public bool TryGetOutput(int fanIndex, out int rpm) {
      lock (_sync) {
        rpm = -1;
        if (fanIndex < 0 || fanIndex >= FanCount) return false;
        if (!_fans[fanIndex].Initialized) return false;
        rpm = _fans[fanIndex].OutputRpm;
        return true;
      }
    }

    public int CurrentOutput(int fanIndex) {
      lock (_sync) {
        if (fanIndex < 0 || fanIndex >= FanCount) return -1;
        return _fans[fanIndex].Initialized ? _fans[fanIndex].OutputRpm : -1;
      }
    }

    /// <summary>返回本扇输出 RPM；-1 表示无可用曲线/输入。</summary>
    public int Update(int fanIndex, float rawTemp, Dictionary<float, List<int>> map, SmartFanSettings settings) {
      if (settings == null) throw new ArgumentNullException(nameof(settings));
      if (fanIndex < 0 || fanIndex >= FanCount) return -1;
      if (map == null || map.Count == 0) return -1;
      if (float.IsNaN(rawTemp) || float.IsInfinity(rawTemp) || rawTemp <= 0) {
        lock (_sync) return _fans[fanIndex].Initialized ? _fans[fanIndex].OutputRpm : -1;
      }

      lock (_sync) {
        var st = _fans[fanIndex];
        if (!st.Initialized) {
          // 初始化与更新互斥；种子直接取本轮有效输入，避免首拍从旧/异源温度起跳。
          st.SmoothedTemp = rawTemp;
          st.AcceptedTemp = rawTemp;
          st.AcceptedRpm = FanCurveMath.InterpolateRpm(map, fanIndex, rawTemp);
          st.OutputRpm = st.AcceptedRpm;
          st.LastTargetRpm = st.AcceptedRpm;
          st.Initialized = true;
          return st.OutputRpm;
        }

        bool rising = rawTemp >= st.SmoothedTemp;
        float alpha = rising ? settings.AlphaUp : settings.AlphaDown;
        if (settings.Idle) alpha = settings.IdleAlpha;
        st.SmoothedTemp += alpha * (rawTemp - st.SmoothedTemp);

        bool accept = settings.Hysteresis <= 0f
          || Math.Abs(st.SmoothedTemp - st.AcceptedTemp) >= settings.Hysteresis;
        int previousTarget = st.LastTargetRpm;
        int target = st.AcceptedRpm;
        if (accept) {
          st.AcceptedTemp = st.SmoothedTemp;
          target = FanCurveMath.InterpolateRpm(map, fanIndex, st.SmoothedTemp);
          st.AcceptedRpm = target;
        }
        st.LastTargetRpm = target;

        if (target > st.OutputRpm) {
          // 降温途中目标仍在往下走时保持当前输出（避免限速后被抬回）；
          // 目标稳定后允许收敛到目标；升温方向始终立即抬升。
          if (rising || target >= previousTarget) st.OutputRpm = target;
        } else if (target < st.OutputRpm) {
          int maxDrop = (int)(settings.StepDownRpmPerSecond * _dtSeconds);
          if (maxDrop < 0) maxDrop = 0;
          st.OutputRpm = (st.OutputRpm - maxDrop > target) ? st.OutputRpm - maxDrop : target;
        }
        return st.OutputRpm;
      }
    }
  }

  /// <summary>0x2E 载荷编码：区分“硬件三通道”与“可选第三扇目标”。</summary>
  internal static class FanLevelEncoder {
    public static int ClampLevel(int value) => value < 0 ? 0 : value > 255 ? 255 : value;

    /// <summary>RPM→EC 档位，只转换一次。负值钳 0（-1 不得变成 0xFF 最高速）。</summary>
    public static int RpmToLevel(int rpm) => ClampLevel(rpm < 0 ? 0 : rpm / 100);

    public static int ResolveFan3Level(int fan1Level, int fan2Level, int? fan3Level) {
      int l1 = ClampLevel(fan1Level);
      int l2 = ClampLevel(fan2Level);
      return ClampLevel(fan3Level.HasValue ? fan3Level.Value : (l1 + l2) / 2);
    }

    public static byte[] BuildPayload(int fan1Level, int fan2Level, int? fan3Level,
        bool threeFanChannels, bool dustClean, Func<int, bool> reversible) {
      int l1 = ClampLevel(fan1Level);
      int l2 = ClampLevel(fan2Level);
      int l3 = ResolveFan3Level(l1, l2, fan3Level);
      if (dustClean) {
        if (reversible != null && reversible(0)) l1 = ClampLevel(l1 + 128);
        if (reversible != null && reversible(1)) l2 = ClampLevel(l2 + 128);
        if (threeFanChannels && reversible != null && reversible(2)) l3 = ClampLevel(l3 + 128);
      }
      if (!threeFanChannels) return new[] { (byte)l1, (byte)l2 };
      return new[] { (byte)l1, (byte)l2, (byte)l3 };
    }
  }

  internal enum FanTempStatus { NoData = 0, Fresh = 1, ShortLoss = 2, SustainedLoss = 3, Fallback = 4 }

  /// <summary>带来源优先级/单调时间戳的温度通道。非法值不刷新时间戳，也不覆盖旧值。</summary>
  internal sealed class TemperatureTracker {
    readonly object _sync = new object();
    readonly double _freshSeconds;
    readonly double _holdSeconds;
    readonly float _minValue;
    readonly float _maxValue;
    bool _hasValue;
    float _value = -1;
    long _lastMs = long.MinValue;
    int _source;

    public TemperatureTracker(double freshSeconds, double holdSeconds,
        float minValue = 1f, float maxValue = 120f) {
      _freshSeconds = freshSeconds;
      _holdSeconds = holdSeconds;
      _minValue = minValue;
      _maxValue = maxValue;
    }

    public double AgeSeconds(long nowMs) {
      lock (_sync) {
        if (!_hasValue) return double.MaxValue;
        double age = (nowMs - _lastMs) / 1000.0;
        return age < 0 ? 0 : age;
      }
    }

    public bool TryPublish(float value, int source, long nowMs) {
      if (float.IsNaN(value) || float.IsInfinity(value) || value < _minValue || value > _maxValue) return false;
      lock (_sync) {
        // 低优先级源在高效源仍新鲜时不得抢写；失效后自动接管。
        if (_hasValue && source > _source && AgeSeconds(nowMs) <= _freshSeconds) return false;
        _value = value;
        _lastMs = nowMs;
        _source = source;
        _hasValue = true;
        return true;
      }
    }

    public bool TryRead(long nowMs, out float value, out FanTempStatus status) {
      lock (_sync) {
        value = _value;
        if (!_hasValue) { status = FanTempStatus.NoData; value = -1; return false; }
        double age = (nowMs - _lastMs) / 1000.0;
        if (age < 0) age = 0;
        if (age <= _freshSeconds) { status = FanTempStatus.Fresh; return true; }
        if (age <= _holdSeconds) { status = FanTempStatus.ShortLoss; return false; }
        status = FanTempStatus.SustainedLoss;
        return false;
      }
    }

    public void Invalidate() {
      lock (_sync) {
        _hasValue = false;
        _value = -1;
        _lastMs = long.MinValue;
        _source = 0;
      }
    }
  }

  internal sealed class FanTemperatureInputs {
    public FanTempStatus CpuStatus;
    public float CpuTemp = -1;
    public bool MonitorGpu = true;
    public bool GpuPresent;
    public FanTempStatus GpuStatus;
    public float GpuTemp = -1;
    public bool FanSync = true;
    public FanTempStatus IrStatus;
    public float IrTemp = -1;
    public float AmbientFallback = -1;
  }

  internal struct FanTemperatureDecision {
    public float Temperature;
    public FanTempStatus Status;
  }

  /// <summary>温度失效策略：短时丢样保持，持续失联才用可验证的保守回退；冷启动无数据不猜。</summary>
  internal static class FanTemperaturePolicy {
    public static FanTemperatureDecision Resolve(int fanIndex, FanTemperatureInputs i) {
      if (i == null) return new FanTemperatureDecision { Temperature = -1, Status = FanTempStatus.NoData };
      bool gpuFresh = i.MonitorGpu && i.GpuPresent && i.GpuStatus == FanTempStatus.Fresh;
      bool gpuPresent = i.MonitorGpu && i.GpuPresent;

      if (i.FanSync && i.MonitorGpu && gpuPresent) {
        if (i.CpuStatus == FanTempStatus.Fresh && gpuFresh)
          return FreshWithIr(Math.Max(i.CpuTemp, i.GpuTemp), i);
        if (i.CpuStatus == FanTempStatus.ShortLoss || i.GpuStatus == FanTempStatus.ShortLoss)
          return new FanTemperatureDecision { Temperature = -1, Status = FanTempStatus.ShortLoss };
        // 一侧仍有新鲜值、另一侧从未供数/已持续失联：降级使用已知值 + 环境回退。
        if (i.CpuStatus == FanTempStatus.Fresh)
          return FallbackWithIr(Math.Max(i.CpuTemp, i.AmbientFallback), i);
        if (gpuFresh)
          return FallbackWithIr(Math.Max(i.GpuTemp, i.AmbientFallback), i);
        float known = Math.Max(
          i.CpuStatus == FanTempStatus.SustainedLoss ? i.CpuTemp : -1,
          i.GpuStatus == FanTempStatus.SustainedLoss ? i.GpuTemp : -1);
        return Degraded(known, i, i.CpuStatus == FanTempStatus.SustainedLoss || i.GpuStatus == FanTempStatus.SustainedLoss);
      }

      if (fanIndex == 0) return FromStatus(i.CpuStatus, i.CpuTemp, i);
      if (gpuFresh) return FreshWithIr(i.GpuTemp, i);
      if (gpuPresent && i.GpuStatus == FanTempStatus.ShortLoss)
        return new FanTemperatureDecision { Temperature = -1, Status = FanTempStatus.ShortLoss };
      if (gpuPresent && i.GpuStatus == FanTempStatus.SustainedLoss) {
        // 独显数据失联：用 CPU 已知值 + 环境回退，绝不把旧 GPU 值当降温证据。
        return Degraded(i.CpuStatus == FanTempStatus.Fresh ? i.CpuTemp : -1, i, true);
      }
      // 独显休眠（GpuPresent=false）按既有行为回退 CPU。
      return FromStatus(i.CpuStatus, i.CpuTemp, i);
    }

    public static FanTemperatureDecision ResolveFan3(FanTemperatureInputs i) {
      if (i == null) return new FanTemperatureDecision { Temperature = -1, Status = FanTempStatus.NoData };
      float max = -1;
      bool fresh = false;
      if (i.CpuStatus == FanTempStatus.Fresh) { max = Math.Max(max, i.CpuTemp); fresh = true; }
      if (i.MonitorGpu && i.GpuPresent && i.GpuStatus == FanTempStatus.Fresh) { max = Math.Max(max, i.GpuTemp); fresh = true; }
      if (i.IrStatus == FanTempStatus.Fresh) { max = Math.Max(max, i.IrTemp); fresh = true; }
      if (fresh) return new FanTemperatureDecision { Temperature = max, Status = FanTempStatus.Fresh };
      if (i.CpuStatus == FanTempStatus.ShortLoss || i.GpuStatus == FanTempStatus.ShortLoss)
        return new FanTemperatureDecision { Temperature = -1, Status = FanTempStatus.ShortLoss };
      if (i.CpuStatus == FanTempStatus.SustainedLoss || i.GpuStatus == FanTempStatus.SustainedLoss)
        return Degraded(max, i, true);
      return new FanTemperatureDecision { Temperature = -1, Status = FanTempStatus.NoData };
    }

    static FanTemperatureDecision FromStatus(FanTempStatus status, float temp, FanTemperatureInputs i) {
      switch (status) {
        case FanTempStatus.Fresh: return FreshWithIr(temp, i);
        case FanTempStatus.ShortLoss: return new FanTemperatureDecision { Temperature = -1, Status = status };
        case FanTempStatus.SustainedLoss: return Degraded(temp, i, true);
        default: return new FanTemperatureDecision { Temperature = -1, Status = FanTempStatus.NoData };
      }
    }

    static FanTemperatureDecision FreshWithIr(float temp, FanTemperatureInputs i) {
      if (i.IrStatus == FanTempStatus.Fresh) temp = Math.Max(temp, i.IrTemp);
      return new FanTemperatureDecision { Temperature = temp, Status = FanTempStatus.Fresh };
    }

    static FanTemperatureDecision FallbackWithIr(float temp, FanTemperatureInputs i) {
      if (i.IrStatus == FanTempStatus.Fresh) temp = Math.Max(temp, i.IrTemp);
      return new FanTemperatureDecision { Temperature = temp, Status = FanTempStatus.Fallback };
    }

    static FanTemperatureDecision Degraded(float known, FanTemperatureInputs i, bool sustained) {
      if (!sustained) return new FanTemperatureDecision { Temperature = -1, Status = FanTempStatus.NoData };
      if (i.AmbientFallback > 0)
        return new FanTemperatureDecision { Temperature = Math.Max(known, i.AmbientFallback), Status = FanTempStatus.Fallback };
      return new FanTemperatureDecision { Temperature = known, Status = FanTempStatus.SustainedLoss };
    }
  }

  /// <summary>第三扇曲线：草稿构建不修改运行时查表；切换预设时整体替换，清除失效映射。</summary>
  internal static class Fan3CurvePolicy {
    public static List<(float temp, int rpm)> DefaultDraft() {
      return new List<(float temp, int rpm)> {
        (40f, 1500), (60f, 2200), (80f, 3400), (95f, 4800)
      };
    }

    public static List<(float temp, int rpm)> BuildDraft(List<(float temp, int rpm)> saved) {
      if (saved != null && saved.Count >= 2)
        return saved.OrderBy(p => p.temp).ToList();
      return DefaultDraft();
    }

    public static void Replace(Dictionary<float, List<int>> map, IEnumerable<(float temp, int rpm)> points) {
      if (map == null) return;
      map.Clear();
      if (points == null) return;
      foreach (var p in points) {
        if (!map.TryGetValue(p.temp, out var list)) {
          list = new List<int>();
          map[p.temp] = list;
        }
        list.Add(p.rpm);
      }
    }
  }

  internal enum ProtectionAction { None = 0, Enter = 1, Exit = 2 }

  /// <summary>高温保护状态机：只看新鲜原始 CPU 温度；失联不解除；退出目标取最新用户选择。</summary>
  internal static class FanProtectionPolicy {
    public const float EnterCpuTemp = 95f;
    public const float ExitCpuTemp = 80f;

    public static ProtectionAction Evaluate(bool enabled, bool active, bool cpuFresh, float rawCpuTemp) {
      if (active) {
        if (!enabled) return ProtectionAction.Exit;
        if (!cpuFresh) return ProtectionAction.None; // 失联不得自动解除
        return rawCpuTemp < ExitCpuTemp ? ProtectionAction.Exit : ProtectionAction.None;
      }
      if (enabled && cpuFresh && rawCpuTemp > EnterCpuTemp) return ProtectionAction.Enter;
      return ProtectionAction.None;
    }

    /// <summary>保护期间取正常需求、降温曲线需求、当前已有输出三者的最大值，绝不反向降速。</summary>
    public static int ProtectedLevel(int normalLevel, int protectionLevel, int currentLevel) {
      int max = Math.Max(normalLevel, protectionLevel);
      return Math.Max(max, currentLevel);
    }

    /// <summary>退出时：用户改过模式则用当前值，否则撤销保护临时覆盖，恢复进入前配置。</summary>
    public static void ResolveExitTarget(string currentControl, string currentTable,
        string savedControl, string savedTable, string overrideControl, string overrideTable,
        bool userChanged, out string fanControl, out string fanTable) {
      bool untouched = !userChanged
        && string.Equals(currentControl, overrideControl, StringComparison.Ordinal)
        && string.Equals(currentTable, overrideTable, StringComparison.Ordinal);
      if (untouched) {
        fanControl = savedControl ?? "";
        fanTable = savedTable ?? "";
      } else {
        fanControl = currentControl ?? "";
        fanTable = currentTable ?? "";
      }
    }
  }

  /// <summary>
  /// 统一提交点：旧 tick 携带过期 version 时拒绝写入；写入串行化，避免旧回调覆盖新模式。
  /// 版本在模式切换/保护进入退出/清灰时递增。
  /// </summary>
  internal sealed class FanWriteGate {
    readonly object _sync = new object();
    long _version;

    public long CurrentVersion {
      get { lock (_sync) return _version; }
    }

    public long Bump() {
      lock (_sync) return ++_version;
    }

    public bool TryWrite(long version, Action write) {
      if (write == null) return false;
      lock (_sync) {
        if (version != _version) return false;
        write();
        return true;
      }
    }
  }
}
