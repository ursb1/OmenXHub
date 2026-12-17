using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OmenSuperHub.Services;

namespace FanTests {
  [TestClass]
  public class G_HardwareFixTests {
    public TestContext TestContext { get; set; }

    static FanControlConfig Fixed(string control) {
      return new FanControlConfig { Control = control, Table = "cool", FanSync = true };
    }

    [TestMethod]
    public void G1_AdvancedAccessOff_BlocksEcAndCoReplay_WithoutClearingHistory() {
      // EC 直写：关闭开关时既不探测也不写，返回失败不假报成功。
      int ecProbe = 0, ecWrite = 0;
      var ack = FanWriteFallbackPolicy.Execute(false, false, false, false,
        () => { ecProbe++; return true; }, () => { ecWrite++; return true; });
      Assert.AreEqual(FanWriteAck.Failed, ack);
      Assert.AreEqual(0, ecProbe);
      Assert.AreEqual(0, ecWrite);

      // WMI 成功时即使允许高级访问也不探测 EC。
      ack = FanWriteFallbackPolicy.Execute(true, true, false, false,
        () => { ecProbe++; return true; }, () => { ecWrite++; return true; });
      Assert.AreEqual(FanWriteAck.Wmi, ack);
      Assert.AreEqual(0, ecProbe);
      Assert.AreEqual(0, ecWrite);

      // AMD 全核/分核 CO（含预设重放）：关闭时零调用并明确失败，历史配置值保留在输入中。
      int coCalls = 0;
      var failures = AmdCoApplyPolicy.Apply(false, -25, new Dictionary<int, int> { { 0, -20 } },
        _ => { coCalls++; return 1; }, _ => { coCalls++; return 1; });
      TestContext.WriteLine($"G1 disabled CO calls={coCalls}, failures={failures.Count}");
      Assert.AreEqual(1, failures.Count);
      Assert.IsTrue(failures[0].Contains("高级硬件访问"));
      Assert.AreEqual(0, coCalls);

      // 开启后按全核→分核顺序调用。
      var order = new List<string>();
      failures = AmdCoApplyPolicy.Apply(true, -20, new Dictionary<int, int> { { 0, -10 }, { 1, 0 } },
        v => { order.Add($"all:{v}"); return 1; },
        d => { order.Add($"per:{d.Count}"); return 1; });
      Assert.AreEqual(0, failures.Count);
      CollectionAssert.AreEqual(new[] { "all:-20", "per:2" }, order);
    }

    [TestMethod]
    public void G2_EcFallback_WmiFirst_OnlyNormalDualFan_AndAckCorrect() {
      int probe = 0, write = 0;
      // 普通双扇 WMI 成功：不探测 EC，回执 Wmi。
      var ack = FanWriteFallbackPolicy.Execute(true, true, false, false,
        () => { probe++; return true; }, () => { write++; return true; });
      Assert.AreEqual(FanWriteAck.Wmi, ack);
      Assert.AreEqual(0, probe);
      Assert.AreEqual(0, write);

      // 普通双扇 WMI 失败 + 允许高级访问：EC 探测并回退成功 -> EcFallback。
      ack = FanWriteFallbackPolicy.Execute(false, true, false, false,
        () => { probe++; return true; }, () => { write++; return true; });
      Assert.AreEqual(FanWriteAck.EcFallback, ack);
      Assert.AreEqual(1, probe);
      Assert.AreEqual(1, write);

      // 普通双扇 WMI 失败 + EC 失败 -> Failed。
      probe = write = 0;
      ack = FanWriteFallbackPolicy.Execute(false, true, false, false,
        () => { probe++; return true; }, () => { write++; return false; });
      Assert.AreEqual(FanWriteAck.Failed, ack);
      Assert.AreEqual(1, probe);
      Assert.AreEqual(1, write);

      // 清灰/三扇/开关关闭：EC 调用次数为零。
      foreach (var scenario in new[] {
        (enable: true, dust: true, three: false, name: "dust"),
        (enable: true, dust: false, three: true, name: "three-fan"),
        (enable: false, dust: false, three: false, name: "disabled"),
      }) {
        probe = write = 0;
        ack = FanWriteFallbackPolicy.Execute(false, scenario.enable, scenario.dust, scenario.three,
          () => { probe++; return true; }, () => { write++; return true; });
        TestContext.WriteLine($"G2 {scenario.name}: ack={ack}, ecProbe={probe}, ecWrite={write}");
        Assert.AreEqual(FanWriteAck.Failed, ack, scenario.name);
        Assert.AreEqual(0, probe, scenario.name);
        Assert.AreEqual(0, write, scenario.name);
      }
    }

    [TestMethod]
    public void G3_AmdPower_SingleRequest_PptFirst_ZeroClears_UnsetNoZero() {
      var calls = new List<string>();
      Action<bool, int, string, int, int> applyRound = (isAmd, ppt, cpuPower, pl1, pl2) => {
        var req = CpuPowerLimitPolicy.Resolve(isAmd, CpuPowerLimitPolicy.ConfigValueForPreset(ppt),
          cpuPower, pl1, pl2);
        CpuPowerLimitPolicy.Apply(req, (a, b) => { calls.Add($"{a}/{b}"); return true; });
      };

      // LightUse：显式 PPT=30 优先，只请求一次 30W（不重复发 25W）。
      applyRound(true, 30, "25 W", 25, 25);
      CollectionAssert.AreEqual(new[] { "30/30" }, calls);

      // 切到 PPT 未设(0)的自定义预设：清除旧 30W 继承，回退通用配置 55W。
      calls.Clear();
      int configPpt = CpuPowerLimitPolicy.ConfigValueForPreset(30);
      Assert.AreEqual(30, configPpt);
      configPpt = CpuPowerLimitPolicy.ConfigValueForPreset(0);
      Assert.AreEqual(0, configPpt);
      applyRound(true, configPpt, "55 W", 55, 55);
      CollectionAssert.AreEqual(new[] { "55/55" }, calls);

      // 未设置通用配置：不写零。
      calls.Clear();
      applyRound(true, 0, "null", -1, -1);
      Assert.AreEqual(0, calls.Count);

      // 恢复路径使用同一解析：仍只请求一次 30W。
      applyRound(true, 30, "25 W", 25, 25);
      CollectionAssert.AreEqual(new[] { "30/30" }, calls);

      // Intel 保留独立 PL1/PL2，不受 AMD PPT 影响。
      calls.Clear();
      applyRound(false, 30, "55 W", 60, 45);
      CollectionAssert.AreEqual(new[] { "60/45" }, calls);
      TestContext.WriteLine("G3 request sequence recorded per scenario");
    }

    [TestMethod]
    public void G4_PresetFanCurve_OnlySmartLoadsCurve_FixedNotOverwritten() {
      var calls = new List<string>();
      Action<string, string> run = (control, table) => {
        calls.Clear();
        FanCurveLoadPolicy.Execute(control, table,
          file => calls.Add("table:" + file),
          () => calls.Add("preset-curve"));
      };

      run("auto", "silent");
      CollectionAssert.AreEqual(new[] { "table:silent.txt" }, calls, "custom silent preset keeps silent table");

      run("smart", "silent");
      CollectionAssert.AreEqual(new[] { "preset-curve" }, calls, "smart loads preset curve only");

      run("6000 RPM", "cool");
      Assert.AreEqual(0, calls.Count, "fixed RPM not overwritten by curve");

      run("50%", "silent");
      Assert.AreEqual(0, calls.Count, "fixed percent not overwritten by curve");
      TestContext.WriteLine("G4 preset fan load sequences verified");
    }

    [TestMethod]
    public void G5_MaxAndDustClean_MutuallyExclusive_RejectNoHardware_StartFailureAborts() {
      var loop = new FanControlLoop();
      var output = new RecordingFanOutput();
      var curves = Rig.DefaultCurves();

      // 最大模式下拒绝清灰：状态不变、不发硬件命令。
      Assert.IsTrue(loop.TrySetMaxMode(true));
      Assert.AreEqual(-1, loop.TryBeginDustClean());
      Assert.IsTrue(loop.MaxModeActive);
      Assert.IsFalse(loop.DustCleanActive);
      var held = Rig.Step(loop, output, Fixed("2000 RPM"), Rig.Temps(true, 60f), curves);
      Assert.IsFalse(held.Write);
      Assert.AreEqual("max-mode", held.Reason);
      Assert.AreEqual(0, output.Commands.Count);

      // 清灰中拒绝最大模式：保持清灰状态，不启用最大模式。
      var loop2 = new FanControlLoop();
      int token = loop2.TryBeginDustClean();
      Assert.IsTrue(token > 0);
      Assert.IsFalse(loop2.TrySetMaxMode(true));
      Assert.IsTrue(loop2.DustCleanActive);
      Assert.IsFalse(loop2.MaxModeActive);
      Assert.AreEqual(0, output.Commands.Count);
      Assert.IsTrue(loop2.EndDustClean(token, true, out _));

      // 清灰启动写入失败立即结束倒计时（不空等 30 秒）。
      Assert.IsFalse(FanDustCleanFlow.ShouldContinueCountdown(false));
      Assert.IsTrue(FanDustCleanFlow.ShouldContinueCountdown(true));
      TestContext.WriteLine($"G5 reject commands={output.Commands.Count}, startFail->continue=false");
    }

    [TestMethod]
    public void G6_MaxModeHardwareFailure_LeavesNoFakeActiveState() {
      var loop = new FanControlLoop();
      var output = new RecordingFanOutput();
      var curves = Rig.DefaultCurves();

      int writes = 0;
      Assert.IsFalse(loop.TrySetMaxMode(true, () => { writes++; return false; }));
      Assert.AreEqual(1, writes);
      Assert.IsFalse(loop.MaxModeActive, "failed hardware write must not leave fake active state");

      var plan = Rig.Step(loop, output, Fixed("2000 RPM"), Rig.Temps(true, 60f), curves);
      Assert.IsTrue(plan.Write);
      Assert.AreEqual(20, plan.Level1);
      CollectionAssert.AreEqual(new[] { "maxoff", "write 20,20,-,three=False,dust=False" }, output.Commands);
    }
  }
}
