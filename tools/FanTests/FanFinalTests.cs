using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OmenSuperHub.Services;

namespace FanTests {
  [TestClass]
  public class F_FinalP0Tests {
    public TestContext TestContext { get; set; }

    static FanControlConfig Fixed(string control) {
      return new FanControlConfig { Control = control, Table = "cool", FanSync = true };
    }

    [TestMethod]
    public void E13_WriteAck_EcFallbackFailure_IsFailed() {
      Assert.AreEqual(FanWriteAck.Wmi, FanWriteAckPolicy.Resolve(true, true, false));
      Assert.AreEqual(FanWriteAck.EcFallback, FanWriteAckPolicy.Resolve(false, true, true));
      Assert.AreEqual(FanWriteAck.Failed, FanWriteAckPolicy.Resolve(false, true, false));
      Assert.AreEqual(FanWriteAck.Failed, FanWriteAckPolicy.Resolve(false, false, false));
      Assert.AreEqual(FanWriteAck.Failed, FanWriteAckPolicy.Resolve(false, true, true, requiresFullPayload: true));
      Assert.AreEqual(FanWriteAck.EcFallback, FanWriteAckPolicy.Resolve(false, true, true, requiresFullPayload: false));
      TestContext.WriteLine("E13 EC fallback false -> Failed");
    }

    [TestMethod]
    public void E14_DustWait_StopsOnAbort_AndDuplicateDoesNotCancelRunningClean() {
      Assert.IsFalse(FanDustCleanWait.ShouldStop(false, false));
      Assert.IsTrue(FanDustCleanWait.ShouldStop(true, false));
      Assert.IsTrue(FanDustCleanWait.ShouldStop(false, true));

      var loop = new FanControlLoop();
      int token = loop.TryBeginDustClean();
      Assert.IsTrue(token > 0);
      Assert.AreEqual(-1, loop.TryBeginDustClean(), "duplicate clean must be rejected");
      Assert.IsFalse(loop.DustCleanAbortRequested, "rejected duplicate must not abort the running clean");
      Assert.IsFalse(loop.TrySetMaxMode(true), "max mode conflicts with dust clean");
      Assert.IsTrue(loop.EndDustClean(token, true, out _));
    }

    [TestMethod]
    public void E15_ManualAndFixed_KeepLossFloor_ButNeverSuppliedIsNotLoss() {
      var loop = new FanControlLoop();
      var output = new RecordingFanOutput();
      var curves = Rig.DefaultCurves();

      var basePlan = Rig.Step(loop, output, Fixed("5000 RPM"),
        Rig.Temps(true, 60f, gpuPresent: true, gpuFresh: true, gpu: 60f), curves);
      Assert.AreEqual(50, basePlan.Level1);

      var lost = Rig.Temps(true, 60f, gpuPresent: true, gpuFresh: true, gpu: 45f);
      lost.CpuStatus = FanTempStatus.ShortLoss;
      var fixedLow = Rig.Step(loop, output, Fixed("2000 RPM"), lost, curves);
      TestContext.WriteLine($"E15 fixed 2000 during loss -> {fixedLow.Level1}");
      Assert.AreEqual(50, fixedLow.Level1, "fixed target must not bypass the confirmed-loss floor");

      var manual = new FanStepInput {
        Version = loop.Version, NowMs = Rig.NextMs(), Config = Fixed("2000 RPM"), Curves = curves,
        Temps = lost, HasManual = true, ManualLevel1 = 20, ManualLevel2 = 20
      };
      var manualPlan = loop.Step(manual);
      TestContext.WriteLine($"E15 manual 20 during loss -> {manualPlan.Level1}");
      Assert.AreEqual(50, manualPlan.Level1, "manual request must not bypass the confirmed-loss floor");

      // 从未供数（NoData）不算失联：允许按请求降档。
      var never = Rig.Temps(true, 60f, gpuPresent: true, gpuFresh: false);
      var manualNoData = new FanStepInput {
        Version = loop.Version, NowMs = Rig.NextMs(), Config = Fixed("2000 RPM"), Curves = curves,
        Temps = never, HasManual = true, ManualLevel1 = 20, ManualLevel2 = 20
      };
      var noDataPlan = loop.Step(manualNoData);
      TestContext.WriteLine($"E15 manual 20 with GPU no-data -> {noDataPlan.Level1}");
      Assert.AreEqual(20, noDataPlan.Level1);
    }

    [TestMethod]
    public void E16_StaleManualRequest_IsRejected_NotRetriedWithNewVersion() {
      Assert.IsFalse(FanCommitPolicy.ShouldRetryStale(manualRequest: true));
      Assert.IsTrue(FanCommitPolicy.ShouldRetryStale(manualRequest: false));

      var loop = new FanControlLoop();
      var output = new RecordingFanOutput();
      var curves = Rig.DefaultCurves();

      long staleVersion = loop.Version;
      var staleManual = new FanStepInput {
        Version = staleVersion, NowMs = Rig.NextMs(), Config = Fixed("2000 RPM"), Curves = curves,
        Temps = Rig.Temps(true, 60f), HasManual = true, ManualLevel1 = 20, ManualLevel2 = 20
      };
      var stalePlan = loop.Step(staleManual);

      loop.Bump();
      var outcome = loop.Commit(stalePlan, output);
      TestContext.WriteLine($"E16 stale manual commit={outcome}, cmds={output.Commands.Count}");
      Assert.AreEqual(FanCommitOutcome.Stale, outcome);
      Assert.AreEqual(0, output.Commands.Count, "stale manual request must not reach hardware");
    }

    [TestMethod]
    public void E17_MaxMode_IsArbitrated_AndHeartbeatDoesNotOverride() {
      var loop = new FanControlLoop();
      var output = new RecordingFanOutput();
      var curves = Rig.DefaultCurves();

      Assert.IsTrue(loop.TrySetMaxMode(true));
      var held = Rig.Step(loop, output, Fixed("2000 RPM"), Rig.Temps(true, 60f), curves);
      TestContext.WriteLine($"E17 heartbeat under max mode write={held.Write}, reason={held.Reason}");
      Assert.IsFalse(held.Write);
      Assert.AreEqual("max-mode", held.Reason);
      Assert.AreEqual(0, output.Commands.Count);

      Assert.IsTrue(loop.TrySetMaxMode(false));
      var normal = Rig.Step(loop, output, Fixed("2000 RPM"), Rig.Temps(true, 60f), curves);
      Assert.IsTrue(normal.Write);
      Assert.AreEqual(20, normal.Level1);
      CollectionAssert.AreEqual(new[] { "maxoff", "write 20,20,-,three=False,dust=False" }, output.Commands);

      // 保护期间禁止新启用最大模式。
      var protectLoop = new FanControlLoop();
      Assert.AreEqual(ProtectionAction.Enter, protectLoop.EvaluateProtection(true, true, 96f));
      Assert.IsFalse(protectLoop.TrySetMaxMode(true));

      // 已成功启用的最大模式进入保护时保留：不发 MaxOff，也不覆盖为较低档。
      var maxThenHeat = new FanControlLoop();
      Assert.IsTrue(maxThenHeat.TrySetMaxMode(true, () => true));
      output.Clear();
      Assert.AreEqual(ProtectionAction.Enter, maxThenHeat.EvaluateProtection(true, true, 96f));
      Assert.IsTrue(maxThenHeat.MaxModeActive, "protection must preserve active max mode");
      Assert.IsFalse(FanProtectionPolicy.ShouldSendMaxOffOnProtectionEnter(maxThenHeat.MaxModeActive),
        "protected max mode must not send MaxOff");
      var protectedMax = Rig.Step(maxThenHeat, output, Fixed("2000 RPM"),
        Rig.Temps(true, 96f), curves, cpuFresh: true, rawCpu: 96f);
      TestContext.WriteLine($"E17 protected max write={protectedMax.Write}, reason={protectedMax.Reason}, cmds={string.Join("|", output.Commands)}");
      Assert.IsFalse(protectedMax.Write);
      Assert.AreEqual("max-mode", protectedMax.Reason);
      Assert.AreEqual(0, output.Commands.Count, "protected max mode must not write lower target");

      // 保护退出仍保持用户选择（最大模式）。
      Assert.AreEqual(ProtectionAction.Exit, maxThenHeat.EvaluateProtection(true, true, 79f));
      var stillMax = Rig.Step(maxThenHeat, output, Fixed("2000 RPM"),
        Rig.Temps(true, 79f), curves, cpuFresh: true, rawCpu: 79f);
      Assert.IsTrue(maxThenHeat.MaxModeActive);
      Assert.IsFalse(stillMax.Write);
      Assert.AreEqual("max-mode", stillMax.Reason);
      Assert.AreEqual(0, output.Commands.Count);

      // 明确关闭后恢复正常调度。
      Assert.IsTrue(maxThenHeat.TrySetMaxMode(false));
      var resumed = Rig.Step(maxThenHeat, output, Fixed("2000 RPM"),
        Rig.Temps(true, 79f), curves, cpuFresh: true, rawCpu: 79f);
      Assert.IsTrue(resumed.Write);
      Assert.AreEqual(20, resumed.Level1);
      CollectionAssert.AreEqual(new[] { "maxoff", "write 20,20,-,three=False,dust=False" }, output.Commands);
    }
  }
}
