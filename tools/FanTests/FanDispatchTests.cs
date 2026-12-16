using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OmenSuperHub.Services;

namespace FanTests {
  /// <summary>记录型硬件：断言完整命令序列，而不是只看某个 Max 入参。</summary>
  sealed class RecordingFanOutput : IFanOutput {
    public readonly List<string> Commands = new List<string>();
    public FanWriteAck Ack = FanWriteAck.Wmi;

    public void MaxOff() { Commands.Add("maxoff"); }

    public FanWriteAck Write(int fan1, int fan2, int? fan3, bool threeFanChannels, bool dustClean) {
      if (Ack == FanWriteAck.Failed) {
        Commands.Add($"fail {fan1},{fan2}");
        return FanWriteAck.Failed;
      }
      string f3 = fan3.HasValue ? fan3.Value.ToString() : "-";
      Commands.Add($"write {fan1},{fan2},{f3},three={threeFanChannels},dust={dustClean}");
      return Ack;
    }

    public void Clear() { Commands.Clear(); }
  }

  static class Rig {
    static long _now;

    public static long NextMs() { return ++_now * 1000L; }

    public static FanTemperatureInputs Temps(bool cpuFresh, float cpu, bool gpuPresent = false,
        bool gpuFresh = false, float gpu = -1, bool fanSync = true, bool useIr = false,
        FanTempStatus irStatus = FanTempStatus.NoData, float ir = -1) {
      return new FanTemperatureInputs {
        CpuStatus = cpuFresh ? FanTempStatus.Fresh : FanTempStatus.NoData,
        CpuTemp = cpu,
        MonitorGpu = gpuPresent,
        GpuPresent = gpuPresent,
        GpuStatus = gpuFresh ? FanTempStatus.Fresh : FanTempStatus.NoData,
        GpuTemp = gpu,
        FanSync = fanSync,
        UseIr = useIr,
        IrStatus = irStatus,
        IrTemp = ir
      };
    }

    public static FanCurveSnapshot DefaultCurves() {
      var c = new FanCurveSnapshot();
      c.Cpu = Curves.CoolDefault();
      c.Gpu = Curves.CoolDefault();
      c.Protection = new List<(float temp, int rpm)> {
        (30f, 2400), (50f, 2800), (60f, 3000), (70f, 3400), (76f, 3800),
        (80f, 4400), (90f, 5000), (100f, 5200), (105f, 6000)
      };
      return c;
    }

    public static FanStepInput Input(FanControlLoop loop, FanControlConfig cfg,
        FanTemperatureInputs temps, FanCurveSnapshot curves, bool threeFan = false,
        bool cpuFresh = false, float rawCpu = -1) {
      return new FanStepInput {
        Version = loop.Version,
        NowMs = NextMs(),
        Config = cfg,
        Temps = temps,
        Curves = curves,
        ThreeFanChannels = threeFan,
        CpuFresh = cpuFresh,
        RawCpuTemp = rawCpu
      };
    }

    public static FanPlan Step(FanControlLoop loop, RecordingFanOutput output, FanControlConfig cfg,
        FanTemperatureInputs temps, FanCurveSnapshot curves, bool threeFan = false,
        bool cpuFresh = false, float rawCpu = -1) {
      var plan = loop.Step(Input(loop, cfg, temps, curves, threeFan, cpuFresh, rawCpu));
      loop.Commit(plan, output);
      return plan;
    }
  }

  [TestClass]
  public class E_ProductionDispatchTests {
    public TestContext TestContext { get; set; }

    static FanControlConfig Fixed(string control) {
      return new FanControlConfig { Control = control, Table = "cool", FanSync = true };
    }

    static FanControlConfig Auto() {
      return new FanControlConfig { Control = "", Table = "cool", FanSync = true };
    }

    [TestMethod]
    public void E1_Protection_DoesNotRewriteConfig_AndFirstCommitKeepsFixed6000() {
      var loop = new FanControlLoop();
      var output = new RecordingFanOutput();
      var cfg = Fixed("6000 RPM"); // 关闭监控、固定最高档、无任何缓存
      var curves = Rig.DefaultCurves();
      var temps = Rig.Temps(cpuFresh: true, cpu: 96f, gpuPresent: false, fanSync: true);

      Assert.AreEqual(ProtectionAction.Enter, loop.EvaluateProtection(true, true, 96f));
      string controlBefore = cfg.Control, tableBefore = cfg.Table;

      var plan = Rig.Step(loop, output, cfg, temps, curves, cpuFresh: true, rawCpu: 96f);

      TestContext.WriteLine($"E1 first commit={plan.Level1}/{plan.Level2}, reason={plan.Reason}, cmds={string.Join("|", output.Commands)}");
      Assert.IsTrue(plan.Write);
      Assert.IsTrue(plan.Level1 >= 60, $"protection must not downgrade fixed 6000 (got {plan.Level1})");
      Assert.AreEqual(controlBefore, cfg.Control);
      Assert.AreEqual(tableBefore, cfg.Table);
      Assert.AreEqual("protection", plan.Reason);
    }

    [TestMethod]
    public void E2_LowDirectWriteDuringProtection_IsRaisedToProtectionFloor() {
      var loop = new FanControlLoop();
      var output = new RecordingFanOutput();
      var curves = Rig.DefaultCurves();
      var cfg = Fixed("6000 RPM");
      Rig.Step(loop, output, cfg, Rig.Temps(true, 96f), curves, cpuFresh: true, rawCpu: 96f);

      Assert.AreEqual(ProtectionAction.Enter, loop.EvaluateProtection(true, true, 96f));
      output.Clear();
      // UI/API/自动化请求 20 档（2000 RPM），保护中不得生效。
      long version = loop.Version;
      var input = new FanStepInput {
        Version = version, NowMs = Rig.NextMs(), Config = Auto(), Curves = curves,
        Temps = Rig.Temps(true, 96f), CpuFresh = true, RawCpuTemp = 96f,
        HasManual = true, ManualLevel1 = 20, ManualLevel2 = 20
      };
      var plan = loop.Step(input);
      loop.Commit(plan, output);

      TestContext.WriteLine($"E2 manual20 -> commit={plan.Level1}/{plan.Level2}, cmds={string.Join("|", output.Commands)}");
      Assert.IsTrue(plan.Level1 >= 50, $"protection floor not applied: {plan.Level1}");
      Assert.IsTrue(plan.Level1 >= 60, $"committed 6000 must remain the floor: {plan.Level1}");
    }

    [TestMethod]
    public void E3_AutoSync_GpuPresentNoData_CpuStillRaises_AndGpuNeverBlocks() {
      var loop = new FanControlLoop();
      var output = new RecordingFanOutput();
      var curves = Rig.DefaultCurves();
      var cfg = Auto();

      var p60 = Rig.Step(loop, output, cfg, Rig.Temps(true, 60f, gpuPresent: true, gpuFresh: false), curves);
      var p90 = Rig.Step(loop, output, cfg, Rig.Temps(true, 90f, gpuPresent: true, gpuFresh: false), curves);

      TestContext.WriteLine($"E3 60C={p60.Level1}, 90C={p90.Level1}");
      Assert.IsTrue(p60.Write, "GPU present but never supplied must not block CPU-driven target");
      Assert.AreEqual(30, p60.Level1);
      Assert.AreEqual(50, p90.Level1, "CPU 90C must reach ~5000 RPM despite GPU no-data");
    }

    [TestMethod]
    public void E4_CpuLoss_DoesNotLowerSpeed_ButHealthyGpuCanRaise() {
      var loop = new FanControlLoop();
      var output = new RecordingFanOutput();
      var curves = Rig.DefaultCurves();
      var cfg = Auto();

      var both = Rig.Step(loop, output, cfg, Rig.Temps(true, 90f, gpuPresent: true, gpuFresh: true, gpu: 85f), curves);
      Assert.AreEqual(50, both.Level1);

      var cpuShort = Rig.Temps(true, 90f, gpuPresent: true, gpuFresh: true, gpu: 45f);
      cpuShort.CpuStatus = FanTempStatus.ShortLoss;
      var at4s = Rig.Step(loop, output, cfg, cpuShort, curves);

      var cpuGone = Rig.Temps(true, 90f, gpuPresent: true, gpuFresh: true, gpu: 45f);
      cpuGone.CpuStatus = FanTempStatus.SustainedLoss;
      var at11s = Rig.Step(loop, output, cfg, cpuGone, curves);

      TestContext.WriteLine($"E4 base=50, 4s={at4s.Level1}, 11s={at11s.Level1}");
      Assert.AreEqual(50, at4s.Level1, "must hold when CPU just lost");
      Assert.AreEqual(50, at11s.Level1, "must hold when CPU lost for 11s");

      var gpuHot = Rig.Temps(true, 90f, gpuPresent: true, gpuFresh: true, gpu: 100f);
      gpuHot.CpuStatus = FanTempStatus.ShortLoss;
      var raised = Rig.Step(loop, output, cfg, gpuHot, curves);
      TestContext.WriteLine($"E4 healthy GPU 100C -> {raised.Level1}");
      Assert.IsTrue(raised.Level1 >= 52, "healthy channel must still be able to raise");
    }

    [TestMethod]
    public void E5_Fan3_HotChannelLoss_DoesNotDropToRemainingCoolChannel() {
      var loop = new FanControlLoop();
      var output = new RecordingFanOutput();
      var curves = Rig.DefaultCurves();
      curves.Fan3 = Curves.Make((40f, 1500), (60f, 2200), (80f, 3400), (95f, 4800));
      var cfg = Auto();

      var hot = Rig.Step(loop, output, cfg, Rig.Temps(true, 95f, gpuPresent: true, gpuFresh: true, gpu: 90f),
        curves, threeFan: true);
      Assert.IsTrue(hot.Level3.HasValue);
      int fan3Hot = hot.Level3.Value;

      var cpuLost = Rig.Temps(true, 95f, gpuPresent: true, gpuFresh: true, gpu: 45f);
      cpuLost.CpuStatus = FanTempStatus.ShortLoss;
      var afterLoss = Rig.Step(loop, output, cfg, cpuLost, curves, threeFan: true);

      TestContext.WriteLine($"E5 fan3 hot={fan3Hot}, after CPU loss={afterLoss.Level3}");
      Assert.AreEqual(fan3Hot, afterLoss.Level3.Value, "fan3 must not follow the remaining cool channel down");
    }

    [TestMethod]
    public void E6_StaleTick_IsRejected_AndNewModeWins() {
      var loop = new FanControlLoop();
      var output = new RecordingFanOutput();
      var curves = Rig.DefaultCurves();

      long staleVersion = loop.Version;
      var staleInput = new FanStepInput {
        Version = staleVersion, NowMs = Rig.NextMs(), Config = Fixed("6000 RPM"),
        Temps = Rig.Temps(true, 60f), Curves = curves
      };
      var stalePlan = loop.Step(staleInput);

      loop.Bump(); // 用户在旧 tick 计算途中切到 2000 RPM
      var newPlan = Rig.Step(loop, output, Fixed("2000 RPM"), Rig.Temps(true, 60f), curves);
      Assert.AreEqual(20, newPlan.Level1);

      var outcome = loop.Commit(stalePlan, output);
      TestContext.WriteLine($"E6 stale commit={outcome}, cmds={string.Join("|", output.Commands)}");
      Assert.AreEqual(FanCommitOutcome.Stale, outcome);
      Assert.AreEqual(1, output.Commands.FindAll(c => c.StartsWith("write")).Count, "stale tick must not write");
    }

    [TestMethod]
    public void E7_DustClean_IsExclusive_AndOverheatEndsCleanBeforeProtection() {
      var loop = new FanControlLoop();
      var output = new RecordingFanOutput();
      var curves = Rig.DefaultCurves();

      Assert.AreEqual(ProtectionAction.Enter, loop.EvaluateProtection(true, true, 96f));
      Assert.AreEqual(-1, loop.TryBeginDustClean(), "protection active must refuse dust clean");

      var loop2 = new FanControlLoop();
      int token = loop2.TryBeginDustClean();
      Assert.IsTrue(token > 0);

      var dustPlan = loop2.Step(Rig.Input(loop2, Auto(), Rig.Temps(true, 60f), curves));
      Assert.IsTrue(dustPlan.DustClean);
      Assert.AreEqual(FanCommitOutcome.Written, loop2.Commit(dustPlan, output));
      Assert.AreEqual("write 0,0,-,three=False,dust=True", output.Commands[output.Commands.Count - 1]);

      // 清灰中过热：不立即抢写，登记中止；清灰结束后转保护。
      Assert.AreEqual(ProtectionAction.None, loop2.EvaluateProtection(true, true, 96f));
      Assert.IsTrue(loop2.DustCleanAbortRequested);
      Assert.IsFalse(loop2.ProtectionActive);

      Assert.IsTrue(loop2.EndDustClean(token, true, out bool activated));
      Assert.IsTrue(activated);

      var protectPlan = loop2.Step(Rig.Input(loop2, Auto(), Rig.Temps(true, 96f), curves, cpuFresh: true, rawCpu: 96f));
      TestContext.WriteLine($"E7 protect after dust={protectPlan.Level1}, cmds={string.Join("|", output.Commands)}");
      Assert.AreEqual("protection", protectPlan.Reason);
      Assert.IsTrue(protectPlan.Level1 >= 50);

      // 旧清灰任务的 finally 不得结束新清灰。
      loop2.EvaluateProtection(true, true, 79f); // 先退出保护，清灰才可再次开始
      int token2 = loop2.TryBeginDustClean();
      Assert.IsTrue(token2 > 0);
      Assert.IsFalse(loop2.EndDustClean(token, true, out _));
      Assert.IsTrue(loop2.DustCleanActive);
    }

    [TestMethod]
    public void E8_FailedWrite_IsNotTreatedAsCommittedFloor() {
      var loop = new FanControlLoop();
      var output = new RecordingFanOutput { Ack = FanWriteAck.Failed };
      var curves = Rig.DefaultCurves();

      var manual = new FanStepInput {
        Version = loop.Version, NowMs = Rig.NextMs(), Config = Auto(), Curves = curves,
        Temps = Rig.Temps(false, -1f), HasManual = true, ManualLevel1 = 90, ManualLevel2 = 90
      };
      var plan = loop.Step(manual);
      Assert.AreEqual(FanCommitOutcome.Failed, loop.Commit(plan, output));
      Assert.AreEqual(-1, loop.CommittedLevel1, "failed write must not become a floor");

      Assert.AreEqual(ProtectionAction.Enter, loop.EvaluateProtection(true, true, 96f));
      output.Ack = FanWriteAck.Wmi;
      var protect = loop.Step(Rig.Input(loop, Auto(), Rig.Temps(false, -1f), curves, cpuFresh: true, rawCpu: 96f));
      TestContext.WriteLine($"E8 protection target after failed write={protect.Level1}");
      Assert.AreEqual(51, protect.Level1, "protection (not the failed 90) must drive the target");
    }

    [TestMethod]
    public void E9_BothFansUseSameRoundSnapshot_AndSharedStepDownBudget() {
      var loop = new FanControlLoop();
      var output = new RecordingFanOutput();
      var curves = new FanCurveSnapshot {
        Cpu = Curves.Make((40f, 2000), (90f, 5000)),
        Gpu = Curves.Make((40f, 2000), (90f, 5000))
      };
      var cfg = new FanControlConfig {
        Control = "smart", FanSync = false, AlphaUp = 1f, AlphaDown = 1f,
        Hysteresis = 0f, StepDownRpmPerSecond = 500, MaxStepDownSeconds = 2.0
      };

      var hot = Rig.Step(loop, output, cfg, Rig.Temps(true, 90f, gpuPresent: true, gpuFresh: true, gpu: 90f, fanSync: false), curves);
      Assert.AreEqual(50, hot.Level1);
      Assert.AreEqual(50, hot.Level2);

      var cool = Rig.Step(loop, output, cfg, Rig.Temps(true, 40f, gpuPresent: true, gpuFresh: true, gpu: 40f, fanSync: false), curves);
      TestContext.WriteLine($"E9 after 1s both={cool.Level1}/{cool.Level2}");
      Assert.AreEqual(45, cool.Level1, "shared dt: one second = 500 RPM = 5 levels");
      Assert.AreEqual(45, cool.Level2, "both fans must consume the same tick budget");
    }

    [TestMethod]
    public void E10_IrOnlyParticipates_WhenSwitchOnAndFresh() {
      var loop = new FanControlLoop();
      var output = new RecordingFanOutput();
      var curves = Rig.DefaultCurves();

      var off = new FanControlConfig { Control = "", FanSync = false, UseIr = false };
      var ignored = Rig.Step(loop, output, off,
        Rig.Temps(true, 60f, fanSync: false, useIr: false, irStatus: FanTempStatus.Fresh, ir: 100f), curves);
      Assert.AreEqual(30, ignored.Level1, "IR must be ignored while UseIrForFanCurve is off");

      var on = new FanControlConfig { Control = "", FanSync = false, UseIr = true };
      var used = Rig.Step(loop, output, on,
        Rig.Temps(true, 60f, fanSync: false, useIr: true, irStatus: FanTempStatus.Fresh, ir: 100f), curves);
      TestContext.WriteLine($"E10 off={ignored.Level1}, on={used.Level1}");
      Assert.AreEqual(52, used.Level1, "fresh IR 100C participates when enabled");
    }

    [TestMethod]
    public void E11_ExitProtection_UsesLatestSelection_NotSavedConfig() {
      var loop = new FanControlLoop();
      var output = new RecordingFanOutput();
      var curves = Rig.DefaultCurves();

      var fixed4k = Fixed("4000 RPM");
      Assert.AreEqual(ProtectionAction.Enter, loop.EvaluateProtection(true, true, 96f));
      var protect = Rig.Step(loop, output, fixed4k, Rig.Temps(true, 96f), curves, cpuFresh: true, rawCpu: 96f);
      Assert.AreEqual(51, protect.Level1);

      // 保护中用户改到 6000：配置立即生效，不依赖“退出恢复”。
      var fixed6k = Fixed("6000 RPM");
      Assert.AreEqual(ProtectionAction.Exit, loop.EvaluateProtection(true, true, 79f));
      var cooled = Rig.Step(loop, output, fixed6k, Rig.Temps(true, 79f), curves, cpuFresh: true, rawCpu: 79f);

      TestContext.WriteLine($"E11 after exit 79C={cooled.Level1}, reason={cooled.Reason}");
      Assert.AreEqual("normal", cooled.Reason);
      Assert.AreEqual(60, cooled.Level1, "79C must follow the latest user selection (6000 RPM)");
    }

    [TestMethod]
    public void E12_NoTemperatureBranch_CannotBypassArbitration() {
      var loop = new FanControlLoop();
      var output = new RecordingFanOutput();
      var curves = Rig.DefaultCurves();
      var cfg = Auto();

      var cold = Rig.Step(loop, output, cfg, Rig.Temps(false, -1f), curves);
      TestContext.WriteLine($"E12 cold start write={cold.Write}, reason={cold.Reason}, cmds={string.Join("|", output.Commands)}");
      Assert.IsFalse(cold.Write, "cold start must only keep alive, never write 0");
      Assert.AreEqual(0, output.Commands.Count);

      var noGpu = Rig.Temps(true, 90f, gpuPresent: false, fanSync: true);
      var hot = Rig.Step(loop, output, cfg, noGpu, curves);
      Assert.AreEqual(50, hot.Level1);
    }
  }
}
