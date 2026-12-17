// FanDispatchCore.cs - 风扇调度/仲裁/提交核心（无硬件、无 WPF、无文件 IO，生产与模拟测试共用）
// 设计要点：
//   1. 每轮先取不可变快照（版本 + 配置 + 曲线 + 温度），双扇共用同版；
//   2. 正常需求、保护需求、已提交档位统一在本类仲裁，任何路径都不得绕过；
//   3. 保护是独立运行时状态，只读用户选择，不改写配置、不替换用户曲线；
//   4. 清灰独占：保护期间拒绝清灰，清灰中过热先中止清灰再进入保护；
//   5. 旧版本 tick / 旧清灰任务在提交点被拒绝，不会回写新状态。
using System;
using System.Collections.Generic;

namespace OmenSuperHub.Services {
  internal enum FanModeKind { Auto = 0, Smart = 1, Fixed = 2 }

  /// <summary>0x2E 写入通道返回：WMI 成功 / EC 回退成功 / 两者都失败。</summary>
  internal enum FanWriteAck { Failed = 0, Wmi = 1, EcFallback = 2 }

  internal enum FanCommitOutcome { Stale = 0, KeepAlive = 1, Written = 2, Failed = 3 }

  /// <summary>写入回执判定：WMI 成功或 EC 回退确实成功才算写入成功。</summary>
  internal static class FanWriteAckPolicy {
    /// <summary>
    /// EC 回退只能写两路普通档位；清灰逆转字节或第三扇通道无法表达时，
    /// 即使 EC 写入本身成功也不得报“完整成功”。
    /// </summary>
    public static FanWriteAck Resolve(bool wmiSucceeded, bool ecAvailable, bool ecSucceeded,
        bool requiresFullPayload = false) {
      if (wmiSucceeded) return FanWriteAck.Wmi;
      if (ecAvailable && ecSucceeded && !requiresFullPayload) return FanWriteAck.EcFallback;
      return FanWriteAck.Failed;
    }
  }

  /// <summary>清灰等待：每秒按“过热中止/任务取消”决定是否提前结束。</summary>
  internal static class FanDustCleanWait {
    public const int TotalSeconds = 30;
    public static bool ShouldStop(bool abortRequested, bool cancelled) {
      return abortRequested || cancelled;
    }
  }

  /// <summary>过期提交重试策略：手动请求不得换版本重试，普通心跳可以重算。</summary>
  internal static class FanCommitPolicy {
    public static bool ShouldRetryStale(bool manualRequest) {
      return !manualRequest;
    }
  }

  /// <summary>可注入硬件出口：生产为 OmenHardware，测试为记录型实现。</summary>
  internal interface IFanOutput {
    void MaxOff();
    FanWriteAck Write(int fan1, int fan2, int? fan3, bool threeFanChannels, bool dustClean);
  }

  internal sealed class FanControlConfig {
    public string Control = "";
    public string Table = "";
    public bool FanSync = true;
    public bool UseIr = false;
    public bool Idle = false;
    public float AlphaUp = 0.3f;
    public float AlphaDown = 0.15f;
    public float IdleAlpha = 0.1f;
    public float Hysteresis = 0.5f;
    public int StepDownRpmPerSecond = 500;
    public double MaxStepDownSeconds = 2.0;

    public FanModeKind Mode {
      get {
        if (Control == "smart" || Control == "custom") return FanModeKind.Smart;
        if (IsFixedControl(Control)) return FanModeKind.Fixed;
        return FanModeKind.Auto;
      }
    }

    public static bool IsFixedControl(string control) {
      return !string.IsNullOrEmpty(control)
        && (control.EndsWith("%") || control.EndsWith(" RPM")
            || control.IndexOf("max", StringComparison.OrdinalIgnoreCase) >= 0);
    }

    /// <summary>固定档位字节，与 FanService.ParseFanRpm 的默认值/钳位口径一致。</summary>
    public int FixedLevel {
      get {
        string c = Control ?? "";
        if (c.IndexOf("max", StringComparison.OrdinalIgnoreCase) >= 0) return 100;
        if (c.EndsWith("%")) {
          int pct;
          if (!int.TryParse(c.TrimEnd('%'), out pct)) pct = 100;
          return FanLevelEncoder.ClampLevel(pct);
        }
        int idx = c.IndexOf(" RPM", StringComparison.Ordinal);
        string rpmText = idx >= 0 ? c.Substring(0, idx) : c;
        int rpm;
        if (!int.TryParse(rpmText.Trim(), out rpm)) rpm = 2500;
        if (rpm < 500) rpm = 500;
        if (rpm > 6000) rpm = 6000;
        return FanLevelEncoder.RpmToLevel(rpm);
      }
    }

    public SmartFanSettings ToSmartSettings() {
      return new SmartFanSettings {
        AlphaUp = AlphaUp, AlphaDown = AlphaDown, IdleAlpha = IdleAlpha,
        Idle = Idle, Hysteresis = Hysteresis,
        StepDownRpmPerSecond = StepDownRpmPerSecond,
        MaxStepDownSeconds = MaxStepDownSeconds
      };
    }
  }

  /// <summary>曲线快照：在锁内复制，算法与提交期间不再触碰运行时表。</summary>
  internal sealed class FanCurveSnapshot {
    public Dictionary<float, List<int>> Cpu = new Dictionary<float, List<int>>();
    public Dictionary<float, List<int>> Gpu = new Dictionary<float, List<int>>();
    public Dictionary<float, List<int>> Fan3 = new Dictionary<float, List<int>>();
    public List<(float temp, int rpm)> Protection = new List<(float temp, int rpm)>();
    public bool HasFan3 { get { return Fan3.Count > 0; } }
  }

  internal sealed class FanStepInput {
    public long Version;
    public long NowMs;
    public FanControlConfig Config = new FanControlConfig();
    public FanCurveSnapshot Curves = new FanCurveSnapshot();
    public FanTemperatureInputs Temps = new FanTemperatureInputs();
    public bool ThreeFanChannels;
    public bool CpuFresh;
    public float RawCpuTemp = -1;
    /// <summary>API/UI 直接请求档位（仍要经过保护与失联下限仲裁）。</summary>
    public bool HasManual;
    public int ManualLevel1;
    public int ManualLevel2;
  }

  internal sealed class FanNormalDemand {
    public bool Usable1, Usable2;
    public bool AllowLower1, AllowLower2;
    public int Level1, Level2;
    public bool HasFan3;
    public int Level3;
    /// <summary>第三扇失联/仅回退温度时只升不降。</summary>
    public bool Fan3AllowLower = true;
    /// <summary>第三扇曲线存在但温度不可用：保持已提交第三扇目标，不按均值降速。</summary>
    public bool Fan3Hold;
  }

  internal sealed class FanPlan {
    public long Version;
    public bool Write;
    public bool DustClean;
    public int Level1, Level2;
    public int? Level3;
    public bool ThreeFanChannels;
    public string Reason = "";
  }

  internal static class FanDemandPolicy {
    public static FanNormalDemand Compute(FanStepInput input, SmartFanController smart) {
      var demand = new FanNormalDemand();
      if (input == null) return demand;
      var cfg = input.Config ?? new FanControlConfig();

      if (input.HasManual) {
        demand.Usable1 = demand.Usable2 = true;
        // 已确认失联时保留输出下限；从未供数（NoData）不算失联。
        bool lost = FanTemperaturePolicy.AnyConfirmedLoss(input.Temps);
        demand.AllowLower1 = demand.AllowLower2 = !lost;
        demand.Level1 = FanLevelEncoder.ClampLevel(input.ManualLevel1);
        demand.Level2 = FanLevelEncoder.ClampLevel(input.ManualLevel2);
        return demand;
      }

      if (cfg.Mode == FanModeKind.Fixed) {
        int level = cfg.FixedLevel;
        demand.Usable1 = demand.Usable2 = true;
        bool lost = FanTemperaturePolicy.AnyConfirmedLoss(input.Temps);
        demand.AllowLower1 = demand.AllowLower2 = !lost;
        demand.Level1 = demand.Level2 = level;
      } else if (cfg.Mode == FanModeKind.Smart) {
        ComputeSmart(input, cfg, smart, demand);
      } else {
        ComputeAuto(input, cfg, demand);
      }

      if (input.ThreeFanChannels && input.Curves != null && input.Curves.HasFan3) {
        var d3 = FanTemperaturePolicy.ResolveFan3(input.Temps);
        if (d3.CanRaise || d3.CanLower) {
          demand.HasFan3 = true;
          demand.Fan3AllowLower = d3.CanLower;
          demand.Level3 = FanLevelEncoder.RpmToLevel(
            FanCurveMath.InterpolateRpm(input.Curves.Fan3, 0, d3.Temperature));
        } else {
          demand.Fan3Hold = true;
        }
      }
      return demand;
    }

    static void ComputeAuto(FanStepInput input, FanControlConfig cfg, FanNormalDemand demand) {
      if (input.Curves.Cpu.Count == 0) return; // 曲线未装载：保持已有输出，绝不写 0
      var d0 = FanTemperaturePolicy.Resolve(0, input.Temps);
      if (d0.CanRaise || d0.CanLower) {
        demand.Usable1 = true;
        demand.AllowLower1 = d0.CanLower;
        // 预设档空闲固定最低档（官方 IDLE_AUTO 语义）：开关开启、空闲且未过热时贴曲线最低转速。
        if (cfg.Idle && d0.Temperature < 60f && input.Curves.Cpu.Count > 0) {
          demand.Level1 = FanLevelEncoder.RpmToLevel(MinRpm(input.Curves.Cpu));
        } else {
          demand.Level1 = FanLevelEncoder.RpmToLevel(
            FanCurveMath.InterpolateRpm(input.Curves.Cpu, 0, d0.Temperature));
        }
      }

      if (cfg.FanSync) {
        // 同步档两扇共用同一决策与同一张表，避免读到不同状态。
        if (demand.Usable1) {
          demand.Usable2 = true;
          demand.AllowLower2 = demand.AllowLower1;
          demand.Level2 = demand.Level1;
        }
        return;
      }

      var d1 = FanTemperaturePolicy.Resolve(1, input.Temps);
      if (!(d1.CanRaise || d1.CanLower)) return;
      bool gpuFresh = input.Temps != null && input.Temps.MonitorGpu && input.Temps.GpuPresent
        && input.Temps.GpuStatus == FanTempStatus.Fresh;
      var map = gpuFresh && input.Curves.Gpu.Count > 0 ? input.Curves.Gpu : input.Curves.Cpu;
      demand.Usable2 = true;
      demand.AllowLower2 = d1.CanLower;
      demand.Level2 = FanLevelEncoder.RpmToLevel(FanCurveMath.InterpolateRpm(map, 1, d1.Temperature));
    }

    static int MinRpm(Dictionary<float, List<int>> map) {
      int min = int.MaxValue;
      foreach (var kv in map) {
        if (kv.Value == null || kv.Value.Count == 0) continue;
        if (kv.Value[0] < min) min = kv.Value[0];
      }
      return min == int.MaxValue ? 0 : min;
    }

    static void ComputeSmart(FanStepInput input, FanControlConfig cfg, SmartFanController smart, FanNormalDemand demand) {
      var settings = cfg.ToSmartSettings();
      smart.BeginTick(input.NowMs, settings.MaxStepDownSeconds);

      var d0 = FanTemperaturePolicy.Resolve(0, input.Temps);
      if (d0.CanRaise || d0.CanLower) {
        int rpm = smart.Update(0, d0.Temperature, input.Curves.Cpu, settings, d0.CanLower);
        if (rpm > 0) {
          demand.Usable1 = true;
          demand.AllowLower1 = d0.CanLower;
          demand.Level1 = FanLevelEncoder.RpmToLevel(rpm);
        }
      }

      if (cfg.FanSync) {
        if (demand.Usable1) {
          demand.Usable2 = true;
          demand.AllowLower2 = demand.AllowLower1;
          demand.Level2 = demand.Level1;
        }
        return;
      }

      var d1 = FanTemperaturePolicy.Resolve(1, input.Temps);
      if (!(d1.CanRaise || d1.CanLower)) return;
      var map = input.Curves.Gpu.Count > 0 ? input.Curves.Gpu : input.Curves.Cpu;
      int rpm1 = smart.Update(1, d1.Temperature, map, settings, d1.CanLower);
      if (rpm1 > 0) {
        demand.Usable2 = true;
        demand.AllowLower2 = d1.CanLower;
        demand.Level2 = FanLevelEncoder.RpmToLevel(rpm1);
      }
    }
  }

  /// <summary>进程内单例：生产代码共用；测试各自 new 独立实例，互不影响。</summary>
  internal static class FanRuntime {
    public static readonly FanControlLoop Loop = new FanControlLoop();
  }

  /// <summary>
  /// 统一调度与提交点：保护 / 清灰 / 手动直写 / 心跳全部经 Step→Commit。
  /// 版本号在模式切换、保护进出、清灰开始结束时递增；提交点校验版本，旧计算不得回写。
  /// </summary>
  internal sealed class FanControlLoop {
    readonly object _sync = new object();
    readonly SmartFanController _smart = new SmartFanController();

    long _version;
    bool _protectActive;
    bool _protectPending;
    bool _dustClean;
    bool _maxMode;
    bool _dustAbort;
    int _dustToken;

    int _last1 = -1, _last2 = -1, _last3 = -1;
    int _prot1 = -1, _prot2 = -1, _prot3 = -1;

    public long Version { get { lock (_sync) return _version; } }
    public bool ProtectionActive { get { lock (_sync) return _protectActive; } }
    public bool DustCleanActive { get { lock (_sync) return _dustClean; } }
    public bool DustCleanAbortRequested { get { lock (_sync) return _dustAbort; } }
    public bool MaxModeActive { get { lock (_sync) return _maxMode; } }
    public int CommittedLevel1 { get { lock (_sync) return _last1; } }
    public int CommittedLevel2 { get { lock (_sync) return _last2; } }
    public int CommittedLevel3 { get { lock (_sync) return _last3; } }

    public void ResetSmartFan() {
      _smart.Reset();
    }

    // 与 Commit 串行发布编辑结果。回调只更新内存，不做文件或硬件 I/O。
    internal bool PublishEditorCurves(Func<bool> publish) {
      lock (_sync) {
        if (!publish()) return false;
        ++_version;
        _smart.Reset();
        return true;
      }
    }

    public long Bump() {
      lock (_sync) return ++_version;
    }

    public void ResetProtection() {
      lock (_sync) {
        _protectActive = false;
        _protectPending = false;
        _prot1 = _prot2 = _prot3 = -1;
        ++_version;
      }
    }

    /// <summary>进入/退出保护；返回实际动作。清灰中过热只登记中止，等清灰有序结束后生效。</summary>
    public ProtectionAction EvaluateProtection(bool enabled, bool cpuFresh, float rawCpu) {
      lock (_sync) {
        var action = FanProtectionPolicy.Evaluate(enabled, _protectActive, cpuFresh, rawCpu);
        if (action == ProtectionAction.Enter) {
          // 保留已成功启用的最大模式：高温保护期间继续保持最大散热，不得撤销或降档。
          _prot1 = _prot2 = _prot3 = -1;
          if (_dustClean) {
            _dustAbort = true;
            _protectPending = true;
            ++_version;
            return ProtectionAction.None;
          }
          _protectActive = true;
          ++_version;
        } else if (action == ProtectionAction.Exit) {
          _protectActive = false;
          _protectPending = false;
          _prot1 = _prot2 = _prot3 = -1;
          ++_version;
        }
        return action;
      }
    }

    /// <summary>清灰独占入口；保护中、最大模式中或清灰中拒绝。返回 token，失败为 -1。</summary>
    public int TryBeginDustClean() {
      lock (_sync) {
        if (_dustClean || _protectActive || _protectPending || _maxMode) return -1;
        _dustClean = true;
        _dustAbort = false;
        ++_dustToken;
        ++_version;
        return _dustToken;
      }
    }

    /// <summary>
    /// 结束清灰。token 不匹配（旧任务 finally）时不动新状态并返回 false；
    /// protectionActivated 表示本次结束把等待中的高温保护转为生效。
    /// </summary>
    public bool EndDustClean(int token, bool protectionEnabled, out bool protectionActivated) {
      protectionActivated = false;
      lock (_sync) {
        if (!_dustClean || token != _dustToken) return false;
        _dustClean = false;
        _dustAbort = false;
        if (_protectPending) {
          _protectPending = false;
          if (protectionEnabled) {
            _protectActive = true;
            _prot1 = _prot2 = _prot3 = -1;
            protectionActivated = true;
          }
        }
        ++_version;
        return true;
      }
    }

    /// <summary>最大模式仲裁：保护/待保护/清灰期间拒绝启用；明确关闭始终允许以恢复正常调度。</summary>
    public bool TrySetMaxMode(bool enabled) {
      lock (_sync) {
        if (_maxMode == enabled) return true;
        if (enabled && (_protectActive || _protectPending || _dustClean)) return false;
        _maxMode = enabled;
        ++_version;
        return true;
      }
    }

    /// <summary>带硬件写入的最大模式仲裁：写入失败不提交状态，避免留下假激活。</summary>
    public bool TrySetMaxMode(bool enabled, Func<bool> hardwareWrite) {
      if (hardwareWrite == null) return TrySetMaxMode(enabled);
      lock (_sync) {
        if (_maxMode == enabled) return true;
        if (enabled && (_protectActive || _protectPending || _dustClean)) return false;
        if (!hardwareWrite()) return false;
        _maxMode = enabled;
        ++_version;
        return true;
      }
    }

    public void RequestDustCleanAbort() {
      lock (_sync) {
        if (!_dustClean) return;
        _dustAbort = true;
        ++_version;
      }
    }

    public FanPlan DustCleanPlan(long version, bool threeFanChannels) {
      return new FanPlan {
        Version = version, Write = true, DustClean = true,
        Level1 = 0, Level2 = 0, ThreeFanChannels = threeFanChannels,
        Reason = "dust-clean"
      };
    }

    /// <summary>计算本轮目标（不写硬件）。保护需求只依赖原始 CPU 温度与内置/降温曲线。</summary>
    public FanPlan Step(FanStepInput input) {
      if (input == null) throw new ArgumentNullException(nameof(input));

      lock (_sync) {
        var plan = new FanPlan { Version = input.Version, ThreeFanChannels = input.ThreeFanChannels };

        if (_dustClean) {
          if (_dustAbort) {
            plan.Write = false;
            plan.Reason = "dust-abort";
            return plan;
          }
          plan.Write = true;
          plan.DustClean = true;
          plan.Reason = "dust-clean";
          return plan;
        }

        if (_maxMode) {
          // 已接受的 0x27 最大模式优先：普通心跳不得用 0x2E 低档覆盖。
          plan.Write = false;
          plan.Reason = "max-mode";
          return plan;
        }

        var demand = FanDemandPolicy.Compute(input, _smart);

        if (_protectActive) {
          if (input.CpuFresh && input.RawCpuTemp > 0 && input.Curves != null
              && input.Curves.Protection != null && input.Curves.Protection.Count >= 2) {
            int level = FanLevelEncoder.RpmToLevel(
              FanCurveMath.InterpolatePoints(input.Curves.Protection, input.RawCpuTemp));
            if (level != _prot1) {
              _prot1 = level;
              _prot2 = level;
              _prot3 = level;
            }
          }
        } else {
          _prot1 = _prot2 = _prot3 = -1;
        }

        int l1 = Pick(demand.Usable1, demand.Level1, demand.AllowLower1, _last1, _prot1);
        int l2 = Pick(demand.Usable2, demand.Level2, demand.AllowLower2, _last2, _prot2);
        if (_protectActive) {
          // 保护期间“可信已有目标”也参与取最大：任何路径都不得把已提交的高档降下来。
          if (_last1 > l1) l1 = _last1;
          if (_last2 > l2) l2 = _last2;
        }

        if (l1 < 0 && l2 < 0) {
          plan.Write = false;
          plan.Reason = "no-fresh-temperature";
          return plan;
        }
        if (l1 < 0) {
          if (!input.Config.FanSync) {
            plan.Write = false;
            plan.Reason = "fan1-held";
            return plan;
          }
          l1 = l2;
        }
        if (l2 < 0) {
          if (!input.Config.FanSync) {
            plan.Write = false;
            plan.Reason = "fan2-held";
            return plan;
          }
          l2 = l1;
        }

        int l3 = (l1 + l2) / 2;
        if (input.ThreeFanChannels) {
          int normal3 = demand.HasFan3 ? demand.Level3 : l3;
          if (demand.HasFan3 && !demand.Fan3AllowLower && _last3 >= 0 && _last3 > normal3)
            normal3 = _last3;
          if (demand.Fan3Hold && _last3 >= 0 && _last3 > normal3) normal3 = _last3;
          int value = normal3;
          if (_prot3 >= 0 && _prot3 > value) value = _prot3;
          if (_protectActive && _last3 >= 0 && _last3 > value) value = _last3;
          l3 = FanLevelEncoder.ClampLevel(value);
        }

        plan.Write = true;
        plan.Level1 = FanLevelEncoder.ClampLevel(l1);
        plan.Level2 = FanLevelEncoder.ClampLevel(l2);
        plan.Level3 = input.ThreeFanChannels ? (int?)l3 : null;
        plan.Reason = _protectActive ? "protection" : "normal";
        return plan;
      }
    }

    /// <summary>
    /// 单扇仲裁：正常需求 / 保护需求 / 已确认写入档位取最大。
    /// 失联或仅回退温度时只允许升速，绝不以缺值/环境温度降速。
    /// </summary>
    static int Pick(bool usable, int target, bool allowLower, int last, int protection) {
      int value;
      if (usable) {
        value = FanLevelEncoder.ClampLevel(target);
        if (!allowLower && last >= 0 && last > value) value = last;
      } else {
        value = last;
      }
      if (protection >= 0 && protection > value) value = protection;
      return value < 0 ? -1 : value;
    }

    /// <summary>提交：版本过期拒绝；清灰期间只接受清灰载荷；写入失败不记为已提交。</summary>
    public FanCommitOutcome Commit(FanPlan plan, IFanOutput output) {
      if (output == null) return FanCommitOutcome.Failed;
      lock (_sync) {
        if (plan == null || plan.Version != _version) return FanCommitOutcome.Stale;
        if (!plan.Write) return FanCommitOutcome.KeepAlive;
        if (_dustClean && !plan.DustClean) return FanCommitOutcome.KeepAlive;

        output.MaxOff();
        var ack = output.Write(plan.Level1, plan.Level2, plan.Level3, plan.ThreeFanChannels, plan.DustClean);
        if (ack == FanWriteAck.Failed) return FanCommitOutcome.Failed;
        if (!plan.DustClean) {
          _last1 = plan.Level1;
          _last2 = plan.Level2;
          _last3 = plan.Level3.HasValue
            ? FanLevelEncoder.ClampLevel(plan.Level3.Value)
            : (plan.Level1 + plan.Level2) / 2;
        }
        return FanCommitOutcome.Written;
      }
    }
  }
}
