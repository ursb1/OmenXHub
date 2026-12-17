// HardwareFixCore.cs - 第二阶段硬件纠错策略（无硬件、无 WPF、无文件 IO，生产与模拟测试共用）
using System;
using System.Collections.Generic;

namespace OmenSuperHub.Services {
  /// <summary>高级硬件访问开关（EC/SMU）统一门控；关闭不等于撤销历史配置。</summary>
  internal static class AdvancedAccessPolicy {
    public const string CoDisabledReason = "AMD CO: 高级硬件访问 (EC/SMU) 未启用";
    public static bool AllowsEcWrite(bool enableEcAccess) { return enableEcAccess; }
    public static bool AllowsCoTuning(bool enableEcAccess) { return enableEcAccess; }
  }

  /// <summary>0x2E 写入路径：先看 WMI 结果；仅普通双扇且允许高级访问时才探测/回退 EC。</summary>
  internal static class FanWriteFallbackPolicy {
    public static bool AllowsEcFallback(bool enableEcAccess, bool dustClean, bool threeFanChannels) {
      return AdvancedAccessPolicy.AllowsEcWrite(enableEcAccess) && !dustClean && !threeFanChannels;
    }

    public static FanWriteAck Execute(bool wmiSucceeded, bool enableEcAccess, bool dustClean,
        bool threeFanChannels, Func<bool> ecAvailable, Func<bool> ecWrite) {
      if (wmiSucceeded) return FanWriteAck.Wmi;
      if (!AllowsEcFallback(enableEcAccess, dustClean, threeFanChannels)) return FanWriteAck.Failed;
      bool available = ecAvailable != null && ecAvailable();
      bool ok = available && ecWrite != null && ecWrite();
      return FanWriteAckPolicy.Resolve(false, available, ok, dustClean || threeFanChannels);
    }
  }

  /// <summary>AMD CO 预设重放/全核/分核：开关关闭时零调用并明确失败。</summary>
  internal static class AmdCoApplyPolicy {
    public static List<string> Apply(bool enableEcAccess, int allCore, Dictionary<int, int> perCore,
        Func<int, int> setAllCore, Func<Dictionary<int, int>, int> applyPerCore) {
      var failures = new List<string>();
      int expectedPerCore = 0;
      if (perCore != null)
        foreach (var kv in perCore) if (kv.Value != 0) expectedPerCore++;
      bool hasCo = allCore != 0 || expectedPerCore > 0;
      if (!AdvancedAccessPolicy.AllowsCoTuning(enableEcAccess)) {
        if (hasCo) failures.Add(AdvancedAccessPolicy.CoDisabledReason);
        return failures;
      }
      if (allCore != 0) {
        int status = setAllCore != null ? setAllCore(allCore) : 0;
        if (status != 1) failures.Add($"SetAllCoreCO({allCore}) 返回 {status}");
      }
      if (expectedPerCore > 0) {
        int okCount = applyPerCore != null ? applyPerCore(perCore) : 0;
        if (okCount < expectedPerCore) failures.Add($"分核 CO 仅 {okCount}/{expectedPerCore} 核成功");
      }
      return failures;
    }
  }

  internal enum CpuPowerRequestKind { None = 0, Single = 1, Pair = 2 }

  internal sealed class CpuPowerRequest {
    public CpuPowerRequestKind Kind;
    public int Pl1;
    public int Pl2;
  }

  /// <summary>CPU 限制请求解析：AMD 显式有效 PPT 优先，否则回退当前预设通用配置；未设置不写零。</summary>
  internal static class CpuPowerLimitPolicy {
    public static int ConfigValueForPreset(int presetPpt) { return presetPpt; }

    public static CpuPowerRequest Resolve(bool isAmd, int amdPpt, string cpuPower, int pl1, int pl2) {
      if (isAmd && amdPpt > 0 && amdPpt <= 255)
        return new CpuPowerRequest { Kind = CpuPowerRequestKind.Single, Pl1 = amdPpt, Pl2 = amdPpt };
      if (string.IsNullOrEmpty(cpuPower) || cpuPower == "null")
        return new CpuPowerRequest { Kind = CpuPowerRequestKind.None };
      if (cpuPower == "max")
        return new CpuPowerRequest { Kind = CpuPowerRequestKind.Pair, Pl1 = 254, Pl2 = 254 };
      if (pl1 >= 10 && pl1 <= 254 && pl2 >= 10 && pl2 <= 254)
        return new CpuPowerRequest { Kind = CpuPowerRequestKind.Pair, Pl1 = pl1, Pl2 = pl2 };
      int value;
      if (int.TryParse((cpuPower ?? "").Replace(" W", "").Trim(), out value) && value >= 10 && value <= 254)
        return new CpuPowerRequest { Kind = CpuPowerRequestKind.Pair, Pl1 = value, Pl2 = value };
      return new CpuPowerRequest { Kind = CpuPowerRequestKind.None };
    }

    public static bool Apply(CpuPowerRequest request, Func<int, int, bool> write) {
      if (request == null || request.Kind == CpuPowerRequestKind.None) return true;
      return write != null && write(request.Pl1, request.Pl2);
    }
  }

  internal enum FanCurveLoadKind { None = 0, Table = 1, PresetCurve = 2 }

  internal sealed class FanCurveLoadPlan {
    public FanCurveLoadKind Kind;
    public string TableFile = "";
  }

  /// <summary>预设硬件风扇曲线/表加载决策：智能才用专属曲线，固定档不覆盖，其余按 FanTable 选表。</summary>
  internal static class FanCurveLoadPolicy {
    public static FanCurveLoadPlan Resolve(string fanControl, string fanTable) {
      if (fanControl == "smart" || fanControl == "custom")
        return new FanCurveLoadPlan { Kind = FanCurveLoadKind.PresetCurve };
      if (FanControlConfig.IsFixedControl(fanControl))
        return new FanCurveLoadPlan { Kind = FanCurveLoadKind.None };
      string table = fanTable == "cool" ? "cool.txt"
        : fanTable == "balanced" ? "balanced.txt"
        : "silent.txt";
      return new FanCurveLoadPlan { Kind = FanCurveLoadKind.Table, TableFile = table };
    }

    public static void Execute(string fanControl, string fanTable,
        Action<string> loadTable, Action applyPresetCurve) {
      var plan = Resolve(fanControl, fanTable);
      if (plan.Kind == FanCurveLoadKind.PresetCurve) {
        if (applyPresetCurve != null) applyPresetCurve();
      } else if (plan.Kind == FanCurveLoadKind.Table) {
        if (loadTable != null) loadTable(plan.TableFile);
      }
    }
  }

  /// <summary>清灰启动写入失败立即结束恢复，避免 30 秒空等。</summary>
  internal static class FanDustCleanFlow {
    public static bool ShouldContinueCountdown(bool startWriteSucceeded) { return startWriteSucceeded; }
  }
}
