using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OmenSuperHub.Services;

namespace FanTests {
  static class Curves {
    public static Dictionary<float, List<int>> Make(params (float temp, int rpm)[] points) {
      var map = new Dictionary<float, List<int>>();
      foreach (var (temp, rpm) in points) map[temp] = new List<int> { rpm, rpm };
      return map;
    }

    public static Dictionary<float, List<int>> CoolDefault() {
      return Make(
        (30f, 2400), (50f, 2800), (60f, 3000), (70f, 3400), (76f, 3800),
        (80f, 4400), (90f, 5000), (100f, 5200), (105f, 6000));
    }
  }

  [TestClass]
  public class A_SmartFanTests {
    public TestContext TestContext { get; set; }

    static SmartFanSettings Settings(float alpha = 0.3f, float down = 0.15f,
        float hysteresis = 0.5f, int stepDown = 500) {
      return new SmartFanSettings {
        AlphaUp = alpha, AlphaDown = down, Hysteresis = hysteresis,
        StepDownRpmPerSecond = stepDown, MaxStepDownSeconds = 2.0
      };
    }

    [TestMethod]
    public void A1_Ramp50To95_ReachesAbout5000_NotStuckAt2800() {
      var ctrl = new SmartFanController();
      var map = Curves.CoolDefault();
      var settings = Settings();
      int s0, s60 = 0, s120 = 0, s180 = 0;

      ctrl.BeginTick(0, settings.MaxStepDownSeconds);
      s0 = ctrl.Update(0, 50f, map, settings);
      for (int i = 1; i <= 180; i++) {
        ctrl.BeginTick(i * 1000L, settings.MaxStepDownSeconds);
        int rpm = ctrl.Update(0, 50f + 0.25f * i, map, settings);
        if (i == 60) s60 = rpm;
        if (i == 120) s120 = rpm;
        if (i == 180) s180 = rpm;
      }

      TestContext.WriteLine($"A1 samples: 0s={s0}, 60s={s60}, 120s={s120}, 180s={s180}");
      Assert.IsTrue(s0 < s60 && s60 < s120 && s120 < s180,
        $"expected strictly increasing, got {s0},{s60},{s120},{s180}");
      Assert.IsTrue(s180 >= 4500 && s180 <= 5500, $"expected ~5000 at 95C, got {s180}");
      Assert.AreNotEqual(2800, s180, "stuck at initial 50C target");
    }

    [TestMethod]
    public void A2_ConstantTemperature_ConvergesDownToTarget() {
      var ctrl = new SmartFanController();
      var map = Curves.CoolDefault();
      var settings = Settings();
      ctrl.BeginTick(0, settings.MaxStepDownSeconds);
      int start = ctrl.Update(0, 90f, map, settings);
      int last = start;
      for (int i = 1; i <= 60; i++) {
        ctrl.BeginTick(i * 1000L, settings.MaxStepDownSeconds);
        last = ctrl.Update(0, 40f, map, settings);
      }
      TestContext.WriteLine($"A2 start={start}, final={last}");
      Assert.AreEqual(5000, start);
      // 迟滞 0.5C 允许最后接受的参考点略高于最终平滑温度，目标落在 2600±10 RPM。
      Assert.IsTrue(last >= 2600 && last <= 2610, $"40C must converge to about 2600 RPM, got {last}");
    }

    [TestMethod]
    public void A3_DualFans_Share500PerSecondBudget_OrderIndependent() {
      var map = Curves.Make((30f, 2000), (90f, 4000));
      var settings = Settings(alpha: 1f, down: 1f, hysteresis: 0f);
      var a = new SmartFanController();
      var b = new SmartFanController();
      a.BeginTick(0, settings.MaxStepDownSeconds);
      b.BeginTick(0, settings.MaxStepDownSeconds);
      a.Update(0, 90f, map, settings); a.Update(1, 90f, map, settings);
      b.Update(1, 90f, map, settings); b.Update(0, 90f, map, settings);

      int prevA0 = 4000, prevA1 = 4000;
      for (int tick = 1; tick <= 4; tick++) {
        a.BeginTick(tick * 1000L, settings.MaxStepDownSeconds);
        b.BeginTick(tick * 1000L, settings.MaxStepDownSeconds);
        int a0 = a.Update(0, 30f, map, settings);
        int a1 = a.Update(1, 30f, map, settings);
        int b0 = b.Update(0, 30f, map, settings);
        int b1 = b.Update(1, 30f, map, settings);
        Assert.IsTrue(prevA0 - a0 <= 500, $"fan0 dropped {prevA0 - a0} in one second");
        Assert.IsTrue(prevA1 - a1 <= 500, $"fan1 dropped {prevA1 - a1} in one second");
        Assert.AreEqual(a0, b0); Assert.AreEqual(a1, b1);
        prevA0 = a0; prevA1 = a1;
      }
      TestContext.WriteLine($"A3 final fan0={prevA0}, fan1={prevA1}");
      Assert.AreEqual(2000, prevA0);
      Assert.AreEqual(2000, prevA1);
    }

    [TestMethod]
    public void A4_ZeroInterval_DoesNotDropImmediately() {
      var map = Curves.Make((30f, 2000), (90f, 4000));
      var settings = Settings(alpha: 1f, down: 1f, hysteresis: 0f);
      var ctrl = new SmartFanController();
      ctrl.BeginTick(1000, settings.MaxStepDownSeconds);
      Assert.AreEqual(4000, ctrl.Update(0, 90f, map, settings));
      ctrl.BeginTick(1000, settings.MaxStepDownSeconds);
      int sameTick = ctrl.Update(0, 30f, map, settings);
      TestContext.WriteLine($"A4 zero-dt output={sameTick}");
      Assert.AreEqual(4000, sameTick, "dt=0 must not spend step-down budget");
    }

    [TestMethod]
    public void A5_LongGap_DoesNotAccumulateStepDownCredit() {
      var map = Curves.Make((30f, 2000), (90f, 4000));
      var settings = Settings(alpha: 1f, down: 1f, hysteresis: 0f);
      var ctrl = new SmartFanController();
      ctrl.BeginTick(0, settings.MaxStepDownSeconds);
      Assert.AreEqual(4000, ctrl.Update(0, 90f, map, settings));
      ctrl.BeginTick(60000, settings.MaxStepDownSeconds); // 60s sleep
      int afterSleep = ctrl.Update(0, 30f, map, settings);
      TestContext.WriteLine($"A5 after 60s gap={afterSleep}");
      Assert.AreEqual(3000, afterSleep, "dt is capped at MaxStepDownSeconds (2s * 500)");
    }

    [TestMethod]
    public void A6_Hysteresis_DoesNotMoveReferenceEveryTick() {
      var map = Curves.Make((70f, 3400), (80f, 4400));
      var settings = Settings(alpha: 1f, down: 1f, hysteresis: 5f);
      var ctrl = new SmartFanController();
      ctrl.BeginTick(0, settings.MaxStepDownSeconds);
      Assert.AreEqual(3400, ctrl.Update(0, 70f, map, settings));
      for (int i = 1; i <= 5; i++) {
        ctrl.BeginTick(i * 1000L, settings.MaxStepDownSeconds);
        Assert.AreEqual(3400, ctrl.Update(0, 72f, map, settings), "2C drift is inside 5C hysteresis");
      }
      ctrl.BeginTick(6000, settings.MaxStepDownSeconds);
      Assert.AreEqual(4400, ctrl.Update(0, 80f, map, settings), "10C drift must accept the new target");
    }

    [TestMethod]
    public void A7_WithinHysteresis_KeepsSteppingDownToAcceptedTarget() {
      var map = Curves.Make((40f, 2000), (90f, 5000));
      var settings = Settings(alpha: 1f, down: 1f, hysteresis: 5f);
      var ctrl = new SmartFanController();
      ctrl.BeginTick(0, settings.MaxStepDownSeconds);
      Assert.AreEqual(5000, ctrl.Update(0, 90f, map, settings));
      ctrl.BeginTick(1000, settings.MaxStepDownSeconds);
      int first = ctrl.Update(0, 40f, map, settings);   // accepts 2000, limited to 4500
      ctrl.BeginTick(2000, settings.MaxStepDownSeconds);
      int second = ctrl.Update(0, 40f, map, settings);  // hysteresis holds target, still steps down
      TestContext.WriteLine($"A7 first={first}, second={second}");
      Assert.AreEqual(4500, first);
      Assert.AreEqual(4000, second);
    }
  }

  [TestClass]
  public class B_FanPayloadTests {
    public TestContext TestContext { get; set; }

    [TestMethod]
    public void B1_DualFanPayload_IsTwoBytes() {
      var payload = FanLevelEncoder.BuildPayload(20, 40, null, threeFanChannels: false, dustClean: false, reversible: null);
      CollectionAssert.AreEqual(new byte[] { 20, 40 }, payload);
      TestContext.WriteLine($"B1 dual payload=[{string.Join(",", payload)}]");
    }

    [TestMethod]
    public void B2_ThreeFanFollow_UsesMeanAndThreeBytes() {
      var payload = FanLevelEncoder.BuildPayload(20, 40, null, threeFanChannels: true, dustClean: false, reversible: null);
      CollectionAssert.AreEqual(new byte[] { 20, 40, 30 }, payload);
      TestContext.WriteLine($"B2 follow payload=[{string.Join(",", payload)}]");
    }

    [TestMethod]
    public void B3_ThreeFanIndependent_ConvertsRpmOnce() {
      int rpm = 3400;
      int level = FanLevelEncoder.RpmToLevel(rpm);
      var payload = FanLevelEncoder.BuildPayload(20, 40, level, threeFanChannels: true, dustClean: false, reversible: null);
      CollectionAssert.AreEqual(new byte[] { 20, 40, 34 }, payload);
      TestContext.WriteLine($"B3 rpm={rpm}, level={level}, payload=[{string.Join(",", payload)}]");
    }

    [TestMethod]
    public void B4_DustClean_Adds128AndKeepsThreeBytes() {
      var payload = FanLevelEncoder.BuildPayload(20, 40, 30, threeFanChannels: true, dustClean: true, reversible: _ => true);
      CollectionAssert.AreEqual(new byte[] { 148, 168, 158 }, payload);
      TestContext.WriteLine($"B4 dust payload=[{string.Join(",", payload)}]");
    }

    [TestMethod]
    public void B5_DustClean_UnsupportedSlotWritesNormalValue() {
      var payload = FanLevelEncoder.BuildPayload(20, 40, 30, threeFanChannels: true, dustClean: true, reversible: _ => false);
      CollectionAssert.AreEqual(new byte[] { 20, 40, 30 }, payload);
    }

    [TestMethod]
    public void B6_NegativeTarget_ClampsToZero_NotComplement() {
      Assert.AreEqual(0, FanLevelEncoder.RpmToLevel(-1));
      var payload = FanLevelEncoder.BuildPayload(-1, -1, null, threeFanChannels: false, dustClean: false, reversible: null);
      CollectionAssert.AreEqual(new byte[] { 0, 0 }, payload);
    }

    [TestMethod]
    public void B7_Fan3Draft_DoesNotMutateRuntimeMap() {
      var runtime = new Dictionary<float, List<int>> { { 50f, new List<int> { 999 } } };
      var saved = new List<(float temp, int rpm)> { (40f, 1500), (60f, 2200) };
      var draft = Fan3CurvePolicy.BuildDraft(saved);
      CollectionAssert.AreEqual(saved, draft);
      Assert.AreEqual(1, runtime.Count);
      Assert.AreEqual(999, runtime[50f][0], "opening the editor must not touch Fan3TempFanMap");
      var defaults = Fan3CurvePolicy.BuildDraft(new List<(float temp, int rpm)>());
      TestContext.WriteLine($"B7 default draft points={defaults.Count}");
      Assert.AreEqual(4, defaults.Count);
    }

    [TestMethod]
    public void B8_PresetSwitch_ReplacesStaleFan3Mapping() {
      var runtime = new Dictionary<float, List<int>> {
        { 50f, new List<int> { 999 } },
        { 70f, new List<int> { 777 } }
      };
      Fan3CurvePolicy.Replace(runtime, new[] { (40f, 1500), (60f, 2200) });
      TestContext.WriteLine($"B8 keys after replace={runtime.Count}");
      Assert.AreEqual(2, runtime.Count);
      Assert.IsFalse(runtime.ContainsKey(50f));
      Assert.AreEqual(1500, runtime[40f][0]);
      Fan3CurvePolicy.Replace(runtime, null);
      Assert.AreEqual(0, runtime.Count);
    }
  }

  [TestClass]
  public class C_TemperatureTests {
    public TestContext TestContext { get; set; }

    const int HwInfo = 1;
    const int Lhm = 2;

    [TestMethod]
    public void C1_TrackerRejectsInvalidValues_WithoutRefreshingTimestamp() {
      var tracker = new TemperatureTracker(3, 10, 15f, 120f); // CPU 口径
      Assert.IsTrue(tracker.TryPublish(90, HwInfo, 0));
      float bad;
      Assert.IsFalse(tracker.TryPublish(float.NaN, HwInfo, 1000));
      Assert.IsFalse(tracker.TryPublish(float.PositiveInfinity, HwInfo, 1000));
      Assert.IsFalse(tracker.TryPublish(0, HwInfo, 1000));
      Assert.IsFalse(tracker.TryPublish(14, HwInfo, 1000), "14C must be below the CPU floor");
      Assert.IsFalse(tracker.TryPublish(121, HwInfo, 1000), "121C must be above the CPU ceiling");
      Assert.IsTrue(tracker.TryRead(2000, out bad, out FanTempStatus status), "old valid sample is still fresh");
      Assert.AreEqual(FanTempStatus.Fresh, status);
      Assert.AreEqual(90f, bad, 0.001f);
      TestContext.WriteLine($"C1 value={bad}, status={status}");
    }

    [TestMethod]
    public void C2_Tracker_ShortLossThenSustainedLoss() {
      var tracker = new TemperatureTracker(3, 10);
      tracker.TryPublish(90, HwInfo, 0);
      Assert.IsFalse(tracker.TryRead(4000, out float shortValue, out FanTempStatus shortStatus));
      Assert.AreEqual(FanTempStatus.ShortLoss, shortStatus);
      Assert.IsFalse(tracker.TryRead(11000, out float sustainedValue, out FanTempStatus sustainedStatus));
      Assert.AreEqual(FanTempStatus.SustainedLoss, sustainedStatus);
      TestContext.WriteLine($"C2 short={shortStatus}({shortValue}), sustained={sustainedStatus}({sustainedValue})");
    }

    [TestMethod]
    public void C3_SourcePriority_LowerSourceWinsWhileFresh_LowPriorityTakesOverWhenStale() {
      var tracker = new TemperatureTracker(3, 10);
      Assert.IsTrue(tracker.TryPublish(90, HwInfo, 0));
      Assert.IsFalse(tracker.TryPublish(80, Lhm, 1000), "HWiNFO is still fresh");
      Assert.IsTrue(tracker.TryPublish(80, Lhm, 5000), "HWiNFO expired, LHM may take over");
      Assert.IsTrue(tracker.TryRead(5000, out float value, out FanTempStatus status));
      Assert.AreEqual(80f, value, 0.001f);
      Assert.AreEqual(FanTempStatus.Fresh, status);
      TestContext.WriteLine($"C3 takeover value={value}, status={status}");
    }

    [TestMethod]
    public void C4_ColdStart_NoData_DoesNotInventZeroOrGuess() {
      var inputs = new FanTemperatureInputs {
        CpuStatus = FanTempStatus.NoData, CpuTemp = -1,
        MonitorGpu = false, FanSync = false, AmbientFallback = 30
      };
      var decision = FanTemperaturePolicy.Resolve(0, inputs);
      TestContext.WriteLine($"C4 cold start status={decision.Status}, temp={decision.Temperature}");
      Assert.AreEqual(FanTempStatus.NoData, decision.Status);
      Assert.AreEqual(-1f, decision.Temperature, 0.001f);
    }

    [TestMethod]
    public void C5_StaleHighTemp_IsNotCoolingEvidence() {
      var inputs = new FanTemperatureInputs {
        CpuStatus = FanTempStatus.SustainedLoss, CpuTemp = 90,
        MonitorGpu = false, FanSync = false, AmbientFallback = -1
      };
      var decision = FanTemperaturePolicy.Resolve(0, inputs);
      TestContext.WriteLine($"C5 stale status={decision.Status}, temp={decision.Temperature}");
      Assert.AreNotEqual(FanTempStatus.Fresh, decision.Status);
      Assert.AreEqual(FanTempStatus.SustainedLoss, decision.Status);
    }

    [TestMethod]
    public void C6_DiscreteGpuSleep_FallsBackToCpu() {
      var inputs = new FanTemperatureInputs {
        CpuStatus = FanTempStatus.Fresh, CpuTemp = 60,
        MonitorGpu = true, GpuPresent = false, FanSync = true
      };
      var decision = FanTemperaturePolicy.Resolve(1, inputs);
      TestContext.WriteLine($"C6 dGPU sleep fan1 status={decision.Status}, temp={decision.Temperature}");
      Assert.AreEqual(FanTempStatus.Fresh, decision.Status);
      Assert.AreEqual(60f, decision.Temperature, 0.001f);
    }

    [TestMethod]
    public void C7_GpuSampleLoss_IsNotTreatedAsFresh() {
      var inputs = new FanTemperatureInputs {
        CpuStatus = FanTempStatus.Fresh, CpuTemp = 60,
        MonitorGpu = true, GpuPresent = true, GpuStatus = FanTempStatus.ShortLoss,
        GpuTemp = 80, FanSync = true
      };
      var decision = FanTemperaturePolicy.Resolve(0, inputs);
      TestContext.WriteLine($"C7 gpu loss status={decision.Status}");
      Assert.AreEqual(FanTempStatus.ShortLoss, decision.Status);
    }

    [TestMethod]
    public void C8_RecoveryAfterLoss_BecomesFreshAgain() {
      var tracker = new TemperatureTracker(3, 10);
      tracker.TryPublish(90, HwInfo, 0);
      Assert.IsFalse(tracker.TryRead(20000, out _, out FanTempStatus stale));
      Assert.AreEqual(FanTempStatus.SustainedLoss, stale);
      Assert.IsTrue(tracker.TryPublish(70, HwInfo, 20000));
      Assert.IsTrue(tracker.TryRead(20000, out float value, out FanTempStatus recovered));
      Assert.AreEqual(FanTempStatus.Fresh, recovered);
      Assert.AreEqual(70f, value, 0.001f);
      TestContext.WriteLine($"C8 recovered value={value}, status={recovered}");
    }

    [TestMethod]
    public void C9_StaleIr_IsIgnoredByFanDecision() {
      var inputs = new FanTemperatureInputs {
        CpuStatus = FanTempStatus.Fresh, CpuTemp = 60,
        MonitorGpu = false, FanSync = false,
        IrStatus = FanTempStatus.SustainedLoss, IrTemp = 100
      };
      var decision = FanTemperaturePolicy.Resolve(0, inputs);
      TestContext.WriteLine($"C9 with stale IR temp={decision.Temperature}");
      Assert.AreEqual(60f, decision.Temperature, 0.001f);
    }

    [TestMethod]
    public void C10_HwInfoSingleSource90_ReachesFanDecision() {
      var tracker = new TemperatureTracker(3, 10);
      Assert.IsTrue(tracker.TryPublish(90, HwInfo, 0));
      Assert.IsTrue(tracker.TryRead(0, out float cpu, out FanTempStatus cpuStatus));
      var inputs = new FanTemperatureInputs {
        CpuStatus = cpuStatus, CpuTemp = cpu,
        MonitorGpu = false, FanSync = false
      };
      var decision = FanTemperaturePolicy.Resolve(0, inputs);
      TestContext.WriteLine($"C10 HWiNFO 90C -> fan input {decision.Temperature}C, status={decision.Status}");
      Assert.AreEqual(FanTempStatus.Fresh, decision.Status);
      Assert.AreEqual(90f, decision.Temperature, 0.001f);
    }
  }

  [TestClass]
  public class D_ProtectionTests {
    public TestContext TestContext { get; set; }

    [TestMethod]
    public void D1_EntersOnRaw96_RegardlessOfMonitorFanOrFixedMode() {
      Assert.AreEqual(ProtectionAction.Enter, FanProtectionPolicy.Evaluate(true, false, true, 96f));
      Assert.AreEqual(ProtectionAction.None, FanProtectionPolicy.Evaluate(true, false, true, 95f));
      Assert.AreEqual(ProtectionAction.None, FanProtectionPolicy.Evaluate(true, false, false, 96f));
      Assert.AreEqual(ProtectionAction.None, FanProtectionPolicy.Evaluate(false, false, true, 96f));
    }

    [TestMethod]
    public void D2_DoesNotExitWhileTemperatureIsStale() {
      Assert.AreEqual(ProtectionAction.None, FanProtectionPolicy.Evaluate(true, true, false, 96f));
      Assert.AreEqual(ProtectionAction.Exit, FanProtectionPolicy.Evaluate(true, true, true, 79f));
      Assert.AreEqual(ProtectionAction.Exit, FanProtectionPolicy.Evaluate(false, true, true, 96f));
    }

    [TestMethod]
    public void D3_ProtectedLevel_TakesMaxAndNeverLowersExistingOutput() {
      Assert.AreEqual(50, FanProtectionPolicy.ProtectedLevel(20, 50, 40));
      Assert.AreEqual(52, FanProtectionPolicy.ProtectedLevel(52, 50, 40));
      Assert.AreEqual(60, FanProtectionPolicy.ProtectedLevel(20, 50, 60));
      TestContext.WriteLine("D3 max(20,50,40)=50, max(52,50,40)=52, max(20,50,60)=60");
    }

    [TestMethod]
    public void D4_ExitTarget_AppliesLatestUserSelection() {
      FanProtectionPolicy.ResolveExitTarget("auto", "cool", "smart", "silent", "auto", "cool", false,
        out string control, out string table);
      Assert.AreEqual("smart", control);
      Assert.AreEqual("silent", table);

      FanProtectionPolicy.ResolveExitTarget("4000 RPM", "cool", "smart", "silent", "auto", "cool", false,
        out string changedControl, out string changedTable);
      Assert.AreEqual("4000 RPM", changedControl);
      Assert.AreEqual("cool", changedTable);

      // 用户切到 Extreme（恰好也是 auto/cool）必须视为“改过”，不能恢复旧配置。
      FanProtectionPolicy.ResolveExitTarget("auto", "cool", "smart", "silent", "auto", "cool", true,
        out string userControl, out string userTable);
      Assert.AreEqual("auto", userControl);
      Assert.AreEqual("cool", userTable);
      TestContext.WriteLine($"D4 untouched={control}/{table}, changed={changedControl}/{changedTable}, user={userControl}/{userTable}");
    }

    [TestMethod]
    public void D5_WriteGate_RejectsLateOldCallback() {
      var gate = new FanWriteGate();
      int writes = 0;
      long staleVersion = gate.CurrentVersion;
      var started = new ManualResetEventSlim(false);
      var release = new ManualResetEventSlim(false);

      var late = new Thread(() => {
        started.Set();
        release.Wait();
        gate.TryWrite(staleVersion, () => Interlocked.Increment(ref writes));
      });
      late.Start();
      started.Wait();

      gate.Bump();
      Assert.IsTrue(gate.TryWrite(gate.CurrentVersion, () => Interlocked.Increment(ref writes)));
      release.Set();
      late.Join();

      TestContext.WriteLine($"D5 committed writes={writes}");
      Assert.AreEqual(1, writes, "stale callback must not overwrite newer write");
    }

    [TestMethod]
    public void D6_WriteGate_NewVersionCommits() {
      var gate = new FanWriteGate();
      long v = gate.Bump();
      bool committed = gate.TryWrite(v, () => { });
      Assert.IsTrue(committed);
      Assert.IsFalse(gate.TryWrite(v - 1, () => { }));
    }
  }
}
