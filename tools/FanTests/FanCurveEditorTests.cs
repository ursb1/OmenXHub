using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OmenSuperHub.Services;

namespace FanTests {
  [TestClass]
  public class FanCurveEditorTests {
    public TestContext TestContext { get; set; }

    static List<(float temp, int rpm)> Curve(params (float temp, int rpm)[] points) {
      return new List<(float temp, int rpm)>(points);
    }

    static FanCurveEditorState NewState(string preset = "GpuPriority") {
      var state = new FanCurveEditorState();
      state.EnsurePreset(preset,
        Curve((20f, 600), (40f, 1600), (60f, 2200), (80f, 3400), (100f, 5200)),
        Curve((20f, 700), (40f, 1400), (60f, 2000), (80f, 3600), (100f, 6200)),
        Curve((40f, 1500), (60f, 2200), (80f, 3400), (95f, 4800)));
      state.ActivatePreset(preset);
      state.ActivateChannel(FanCurveChannel.Cpu);
      return state;
    }

    [TestMethod]
    public void PublishCpuLeavesOtherRuntimeMapsUnchanged() {
      var maps = Rig.DefaultCurves();
      maps.Fan3[40f] = new List<int> { 1234 };
      maps.Gpu[45f] = new List<int> { 2799, 2799 };
      var gpu = maps.Gpu[45f];
      var points = Curve((30f, 1200), (60f, 2311));
      EditorCurveMaps.Update(maps, FanCurveChannel.Cpu, points);
      Assert.AreEqual(2, maps.Cpu.Count);
      Assert.AreEqual(2311, maps.Cpu[60f][0]);
      Assert.AreSame(gpu, maps.Gpu[45f]);
      Assert.AreEqual(1234, maps.Fan3[40f][0]);
    }

    [TestMethod]
    public void PublishingRejectsOldCommitAndSkippedPublishKeepsVersion() {
      var loop = new FanControlLoop();
      var output = new RecordingFanOutput();
      var old = new FanPlan { Write = true, Version = loop.Version };
      Assert.IsFalse(loop.PublishEditorCurves(() => false));
      Assert.AreEqual(old.Version, loop.Version);
      Assert.IsTrue(loop.PublishEditorCurves(() => true));
      Assert.AreEqual(old.Version + 1, loop.Version);
      Assert.AreEqual(FanCommitOutcome.Stale, loop.Commit(old, output));
      Assert.AreEqual(0, output.Commands.Count);
    }

    [TestMethod]
    public void UnsavedThirdDefaultsRequireExplicitActivationAndCanRetry() {
      var editor = new FanCurveEditorState();
      var pair = Curve((20f, 600), (90f, 4000));
      editor.EnsurePreset("A", pair, pair, null);
      editor.ActivateChannel(FanCurveChannel.Fan3);
      Assert.IsFalse(editor.ThirdSaved);
      Assert.IsFalse(editor.IsCurrentPresetDirty);
      var writes = new List<FanCurveChannel>();
      Func<string, FanCurveChannel, List<(float temp, int rpm)>, string> save =
          (k, ch, points) => { writes.Add(ch); return null; };
      editor.Apply("A", save);
      Assert.AreEqual(0, writes.Count);
      Assert.IsFalse(editor.Apply("A", (k, ch, p) => "failed", true).Success);
      Assert.IsFalse(editor.ThirdSaved);
      Assert.IsTrue(editor.Apply("A", save, true).Success);
      Assert.IsTrue(editor.ThirdSaved);
      editor.Apply("A", save, true);
      CollectionAssert.AreEqual(new[] { FanCurveChannel.Fan3 }, writes);
    }

    [TestMethod]
    public void DragClampsBoundsAndRecordsSingleUndoRedo() {
      var state = NewState();
      state.Select(1);
      Assert.IsTrue(state.BeginDrag());

      var first = state.DragTo(200, 99999, lockTemp: false, lockRpm: false);
      Assert.IsTrue(first.Changed && first.Adjusted);
      Assert.AreEqual(59, (int)state.Draft[1].temp);
      Assert.AreEqual(6400, state.Draft[1].rpm);

      var second = state.DragTo(-5, 100, lockTemp: false, lockRpm: false);
      Assert.IsTrue(second.Changed && second.Adjusted);
      Assert.AreEqual(21, (int)state.Draft[1].temp);
      Assert.AreEqual(500, state.Draft[1].rpm);

      var third = state.DragTo(50, 2000, lockTemp: false, lockRpm: false);
      Assert.IsTrue(third.Changed);
      Assert.IsFalse(third.Adjusted);
      Assert.IsTrue(state.EndDrag());

      Assert.AreEqual(50, (int)state.Draft[1].temp);
      Assert.AreEqual(2000, state.Draft[1].rpm);
      Assert.IsTrue(state.Undo());
      Assert.AreEqual(40, (int)state.Draft[1].temp);
      Assert.AreEqual(1600, state.Draft[1].rpm);
      Assert.IsFalse(state.CanUndo);
      Assert.IsTrue(state.Redo());
      Assert.AreEqual(50, (int)state.Draft[1].temp);
      Assert.AreEqual(2000, state.Draft[1].rpm);
    }

    [TestMethod]
    public void DragModifierLocksAndCancelRestores() {
      var state = NewState();
      state.Select(1);
      state.BeginDrag();
      state.DragTo(55, 3000, lockTemp: true, lockRpm: false);
      Assert.AreEqual(40, (int)state.Draft[1].temp);
      Assert.AreEqual(3000, state.Draft[1].rpm);
      state.DragTo(30, 3500, lockTemp: false, lockRpm: true);
      Assert.AreEqual(30, (int)state.Draft[1].temp);
      Assert.AreEqual(3000, state.Draft[1].rpm);
      state.CancelDrag();
      Assert.AreEqual(40, (int)state.Draft[1].temp);
      Assert.AreEqual(1600, state.Draft[1].rpm);
      Assert.IsFalse(state.CanUndo);
      Assert.IsFalse(state.IsDirty(FanCurveChannel.Cpu));
    }

    [TestMethod]
    public void ExactInputKeepsOneRpmAndRejectsInvalidRanges() {
      var state = NewState();
      state.Select(1);
      Assert.IsTrue(state.SetSelectedExact(45, 1234).Changed);
      Assert.AreEqual(45, (int)state.Draft[1].temp);
      Assert.AreEqual(1234, state.Draft[1].rpm);

      Assert.AreEqual(FanCurveEditError.TempRange, state.SetSelectedExact(106, 1234).Error);
      Assert.AreEqual(FanCurveEditError.TempRange, state.SetSelectedExact(19, 1234).Error);
      Assert.AreEqual(FanCurveEditError.RpmRange, state.SetSelectedExact(45, 499).Error);
      Assert.AreEqual(FanCurveEditError.RpmRange, state.SetSelectedExact(45, 6401).Error);
      Assert.AreEqual(FanCurveEditError.TempOrder, state.SetSelectedExact(60, 1234).Error);
      Assert.AreEqual(FanCurveEditError.TempOrder, state.SetSelectedExact(20, 1234).Error);
      Assert.AreEqual(45, (int)state.Draft[1].temp);
      Assert.AreEqual(1234, state.Draft[1].rpm);

      Assert.IsTrue(state.SetSelectedExact(41, 500).Changed);
      Assert.AreEqual(500, state.Draft[1].rpm);
      var up = state.StepSelected(1, 100);
      Assert.IsTrue(up.Changed && !up.Adjusted);
      Assert.AreEqual(42, (int)state.Draft[1].temp);
      Assert.AreEqual(600, state.Draft[1].rpm);

      state.Select(0);
      var clamped = state.StepSelected(-1, -1000);
      Assert.IsTrue(clamped.Changed && clamped.Adjusted);
      Assert.AreEqual(20, (int)state.Draft[0].temp);
      Assert.AreEqual(500, state.Draft[0].rpm);
    }

    [TestMethod]
    public void AddPointAllowsOneDegreeSpacingAndDeleteKeepsTwoPoints() {
      var state = new FanCurveEditorState();
      state.EnsurePreset("P",
        Curve((20f, 600), (22f, 800)),
        Curve((20f, 700), (22f, 900)),
        Curve((40f, 1500), (60f, 2200)));
      state.ActivatePreset("P");
      state.ActivateChannel(FanCurveChannel.Cpu);
      state.Select(0);

      var added = state.AddPoint(21, null);
      Assert.IsTrue(added.Changed);
      Assert.AreEqual(3, state.PointCount);
      Assert.AreEqual(21, (int)state.Draft[1].temp);
      Assert.AreEqual(700, state.Draft[1].rpm);

      Assert.IsTrue(state.AddPoint(105, 9999).Changed);
      Assert.AreEqual(105, (int)state.Draft[state.PointCount - 1].temp);
      Assert.AreEqual(6400, state.Draft[state.PointCount - 1].rpm);

      Assert.IsTrue(state.AddPoint(20, 100).Changed);
      Assert.AreEqual(500, state.Draft[3].rpm);
      Assert.AreEqual(23, (int)state.Draft[3].temp);

      state.Select(0);
      while (state.PointCount > 2) Assert.IsTrue(state.RemoveSelected().Changed);
      var tooFew = state.RemoveSelected();
      Assert.AreEqual(FanCurveEditError.MinPoints, tooFew.Error);
      Assert.AreEqual(2, state.PointCount);

      var full = new List<(float temp, int rpm)>();
      for (int t = 20; t <= 105; t++) full.Add((t, 1000));
      var max = new FanCurveEditorState();
      max.EnsurePreset("Full", full, full, Curve((40f, 1500), (60f, 2200)));
      max.ActivatePreset("Full");
      max.ActivateChannel(FanCurveChannel.Cpu);
      var tooMany = max.AddPoint(30, 1500);
      Assert.AreEqual(FanCurveEditError.MaxPoints, tooMany.Error);
    }

    [TestMethod]
    public void ImportValidatesReplacesDraftUndoableAndDiscardWritesNothing() {
      var state = NewState();
      int writes = 0;
      Func<string, FanCurveChannel, List<(float temp, int rpm)>, string> save = (p, c, pts) => { writes++; return null; };

      Assert.AreEqual(FanCurveEditError.TempRange,
        state.ReplaceCurrentDraft(Curve((20f, 600), (106f, 1000))).Error);
      Assert.AreEqual(FanCurveEditError.RpmRange,
        state.ReplaceCurrentDraft(Curve((20f, 100), (40f, 1000))).Error);
      Assert.AreEqual(FanCurveEditError.TempOrder,
        state.ReplaceCurrentDraft(Curve((20f, 600), (20f, 800))).Error);
      Assert.IsFalse(state.IsDirty(FanCurveChannel.Cpu));

      var imported = state.ReplaceCurrentDraft(Curve((60f, 2400), (25f, 900), (40f, 1500)));
      Assert.IsTrue(imported.Ok && imported.Changed);
      Assert.AreEqual(3, state.PointCount);
      Assert.AreEqual(25, (int)state.Draft[0].temp);
      Assert.AreEqual(40, (int)state.Draft[1].temp);
      Assert.AreEqual(60, (int)state.Draft[2].temp);
      Assert.IsTrue(state.IsDirty(FanCurveChannel.Cpu));

      Assert.IsTrue(state.Undo());
      Assert.AreEqual(20, (int)state.Draft[0].temp);
      Assert.AreEqual(600, state.Draft[0].rpm);
      Assert.IsFalse(state.IsDirty(FanCurveChannel.Cpu));

      Assert.IsTrue(state.ReplaceCurrentDraft(Curve((30f, 1200), (50f, 2500))).Ok);
      Assert.IsTrue(state.DiscardPreset());
      Assert.AreEqual(5, state.PointCount);
      Assert.AreEqual(40, (int)state.Draft[1].temp);
      Assert.AreEqual(1600, state.Draft[1].rpm);
      Assert.IsFalse(state.IsPresetDirty("GpuPriority"));

      var result = state.Apply("GpuPriority", save);
      Assert.IsTrue(result.Success);
      Assert.AreEqual(0, result.Applied.Count);
      Assert.AreEqual(0, writes);
    }

    [TestMethod]
    public void ChannelsAndPresetsKeepIndependentDraftsAndHistory() {
      var state = NewState();
      state.Select(1);
      state.SetSelectedExact(45, 2000);
      Assert.IsTrue(state.IsDirty("GpuPriority", FanCurveChannel.Cpu));
      Assert.IsFalse(state.IsDirty("GpuPriority", FanCurveChannel.Gpu));
      Assert.IsFalse(state.IsDirty("GpuPriority", FanCurveChannel.Fan3));
      Assert.AreEqual(20, (int)state.GetDraft("GpuPriority", FanCurveChannel.Gpu)[0].temp);

      state.ActivateChannel(FanCurveChannel.Gpu);
      state.Select(1);
      state.SetSelectedExact(45, 1800);
      state.ActivateChannel(FanCurveChannel.Cpu);
      Assert.AreEqual(45, (int)state.Draft[1].temp);
      Assert.AreEqual(2000, state.Draft[1].rpm);
      Assert.AreEqual(45, (int)state.GetDraft("GpuPriority", FanCurveChannel.Gpu)[1].temp);
      Assert.AreEqual(1800, state.GetDraft("GpuPriority", FanCurveChannel.Gpu)[1].rpm);

      state.EnsurePreset("Extreme",
        Curve((30f, 2400), (50f, 2800), (100f, 5200)),
        Curve((30f, 2500), (50f, 2900), (100f, 5300)),
        Curve((40f, 1500), (60f, 2200), (95f, 4800)));
      state.ActivatePreset("Extreme");
      Assert.AreEqual(30, (int)state.Draft[0].temp);
      state.Select(1);
      state.SetSelectedExact(55, 3000);
      state.ActivatePreset("GpuPriority");
      Assert.AreEqual(45, (int)state.Draft[1].temp);
      Assert.AreEqual(2000, state.Draft[1].rpm);
      state.ActivatePreset("Extreme");
      Assert.AreEqual(55, (int)state.Draft[1].temp);
      Assert.AreEqual(3000, state.Draft[1].rpm);

      // 同一预设历史跨通道：先撤销 GPU，再撤销 CPU
      state.ActivatePreset("GpuPriority");
      state.ActivateChannel(FanCurveChannel.Gpu);
      Assert.IsTrue(state.Undo());
      Assert.AreEqual(1400, state.GetDraft("GpuPriority", FanCurveChannel.Gpu)[1].rpm);
      Assert.AreEqual(45, (int)state.GetDraft("GpuPriority", FanCurveChannel.Cpu)[1].temp);
      Assert.AreEqual(2000, state.GetDraft("GpuPriority", FanCurveChannel.Cpu)[1].rpm);
      Assert.IsTrue(state.Undo());
      Assert.AreEqual(40, (int)state.GetDraft("GpuPriority", FanCurveChannel.Cpu)[1].temp);
      Assert.AreEqual(1600, state.GetDraft("GpuPriority", FanCurveChannel.Cpu)[1].rpm);
    }

    [TestMethod]
    public void ApplySavesOnlyChangedChannels() {
      var state = NewState();
      state.Select(1);
      state.SetSelectedExact(45, 2000);
      state.ActivateChannel(FanCurveChannel.Gpu);
      state.Select(1);
      state.SetSelectedExact(45, 1800);

      var calls = new List<(string preset, FanCurveChannel channel)>();
      var result = state.Apply("GpuPriority", (preset, channel, points) => {
        calls.Add((preset, channel));
        Assert.IsTrue(FanCurveRules.IsValidCurve(points));
        return null;
      });
      Assert.IsTrue(result.Success);
      CollectionAssert.AreEqual(
        new[] { FanCurveChannel.Cpu, FanCurveChannel.Gpu }, result.Applied);
      Assert.AreEqual(2, calls.Count);
      Assert.AreEqual("GpuPriority", calls[0].preset);
      Assert.IsFalse(state.IsDirty("GpuPriority", FanCurveChannel.Cpu));
      Assert.IsFalse(state.IsDirty("GpuPriority", FanCurveChannel.Gpu));
      Assert.IsFalse(state.IsDirty("GpuPriority", FanCurveChannel.Fan3));
    }

    [TestMethod]
    public void ApplyRejectsPresetChangedAndKeepsFailedDraft() {
      var state = NewState();
      state.Select(1);
      state.SetSelectedExact(45, 2000);
      state.EnsurePreset("Extreme", Curve((30f, 2400), (100f, 5200)),
        Curve((30f, 2500), (100f, 5300)), Curve((40f, 1500), (95f, 4800)));

      int calls = 0;
      state.ActivatePreset("Extreme");
      var rejected = state.Apply("GpuPriority", (preset, channel, points) => { calls++; return null; });
      Assert.IsFalse(rejected.Success);
      Assert.IsTrue(rejected.PresetChanged);
      Assert.AreEqual(0, calls);
      Assert.IsTrue(state.IsDirty("GpuPriority", FanCurveChannel.Cpu));

      // 保存失败保留失败通道草稿，成功通道正常提交
      state.ActivatePreset("GpuPriority");
      state.ActivateChannel(FanCurveChannel.Gpu);
      state.Select(1);
      state.SetSelectedExact(45, 1800);
      var failed = state.Apply("GpuPriority", (preset, channel, points) => {
        calls++;
        return channel == FanCurveChannel.Cpu ? "disk full" : null;
      });
      Assert.IsFalse(failed.Success);
      Assert.AreEqual("disk full", failed.Errors[FanCurveChannel.Cpu]);
      Assert.IsTrue(state.IsDirty("GpuPriority", FanCurveChannel.Cpu));
      Assert.AreEqual(45, (int)state.GetDraft("GpuPriority", FanCurveChannel.Cpu)[1].temp);
      Assert.IsFalse(state.IsDirty("GpuPriority", FanCurveChannel.Gpu));
      Assert.IsTrue(failed.Applied.Contains(FanCurveChannel.Gpu));

      // 保存回调中切走预设：剩余通道拒绝写入
      state.ActivateChannel(FanCurveChannel.Cpu);
      state.SetSelectedExact(46, 2100);
      state.ActivateChannel(FanCurveChannel.Gpu);
      state.Select(1);
      state.SetSelectedExact(46, 1900);
      state.ActivateChannel(FanCurveChannel.Cpu);
      int duringCalls = 0;
      var changedDuring = state.Apply("GpuPriority", (preset, channel, points) => {
        duringCalls++;
        if (channel == FanCurveChannel.Cpu) state.ActivatePreset("Extreme");
        return null;
      });
      Assert.IsFalse(changedDuring.Success);
      Assert.IsTrue(changedDuring.PresetChanged);
      Assert.AreEqual(1, duringCalls);
      Assert.IsTrue(state.IsDirty("GpuPriority", FanCurveChannel.Gpu));
      Assert.AreEqual(46, (int)state.GetDraft("GpuPriority", FanCurveChannel.Gpu)[1].temp);
    }

    [TestMethod]
    public void SimulationUsesDraftInterpolationAndSyncRules() {
      var state = new FanCurveEditorState();
      state.EnsurePreset("P",
        Curve((20f, 600), (50f, 1600), (100f, 3600)),
        Curve((20f, 1000), (50f, 2000), (100f, 4000)),
        Curve((40f, 1500), (60f, 2200), (80f, 3400), (95f, 4800)));
      state.ActivatePreset("P");

      var independent = state.Simulate("P", FanCurveChannel.Cpu, 35f, 80f, false);
      Assert.IsFalse(independent.Sync);
      Assert.IsFalse(independent.GpuDraftIgnored);
      Assert.AreEqual(1100, independent.CpuRpm);
      Assert.AreEqual(3200, independent.GpuRpm);
      Assert.AreEqual(3400, independent.Fan3Rpm);
      Assert.IsTrue(independent.HasWorkingPoint);
      Assert.AreEqual(35f, independent.WorkingTemp);
      Assert.AreEqual(1100, independent.WorkingRpm);

      var gpuWorking = state.Simulate("P", FanCurveChannel.Gpu, 35f, 80f, false);
      Assert.IsTrue(gpuWorking.HasWorkingPoint);
      Assert.AreEqual(80f, gpuWorking.WorkingTemp);
      Assert.AreEqual(3200, gpuWorking.WorkingRpm);

      var fan3Working = state.Simulate("P", FanCurveChannel.Fan3, 35f, 80f, false);
      Assert.IsTrue(fan3Working.HasWorkingPoint);
      Assert.AreEqual(80f, fan3Working.WorkingTemp);
      Assert.AreEqual(3400, fan3Working.WorkingRpm);

      var sync = state.Simulate("P", FanCurveChannel.Gpu, 35f, 80f, true);
      Assert.IsTrue(sync.Sync);
      Assert.IsTrue(sync.GpuDraftIgnored);
      Assert.AreEqual(80f, sync.MaxTemp);
      Assert.AreEqual(2800, sync.CpuRpm);
      Assert.AreEqual(2800, sync.GpuRpm);
      Assert.AreEqual(3400, sync.Fan3Rpm);
      Assert.IsFalse(sync.HasWorkingPoint);
      var syncCpu = state.Simulate("P", FanCurveChannel.Cpu, 35f, 80f, true);
      Assert.IsTrue(syncCpu.HasWorkingPoint);
      Assert.AreEqual(80f, syncCpu.WorkingTemp);
      Assert.AreEqual(2800, syncCpu.WorkingRpm);
      var syncFan3 = state.Simulate("P", FanCurveChannel.Fan3, 35f, 80f, true);
      Assert.IsTrue(syncFan3.HasWorkingPoint);
      Assert.AreEqual(80f, syncFan3.WorkingTemp);
      Assert.AreEqual(3400, syncFan3.WorkingRpm);

      state.ActivateChannel(FanCurveChannel.Cpu);
      state.Select(1);
      Assert.IsTrue(state.SetSelectedExact(50, 2100).Changed);
      var afterEdit = state.Simulate("P", FanCurveChannel.Cpu, 35f, 80f, true);
      Assert.AreEqual(3000, afterEdit.CpuRpm);
    }

    [TestMethod]
    public void CurveRulesEnforceRangesAndSpacing() {
      Assert.IsTrue(FanCurveRules.IsValidCurve(Curve((20f, 500), (21f, 6400))));
      FanCurveEditError err;
      Assert.IsFalse(FanCurveRules.IsValidCurve(Curve((20f, 500)), out err));
      Assert.AreEqual(FanCurveEditError.MinPoints, err);
      Assert.IsFalse(FanCurveRules.IsValidCurve(Curve((19f, 500), (40f, 900)), out err));
      Assert.AreEqual(FanCurveEditError.TempRange, err);
      Assert.IsFalse(FanCurveRules.IsValidCurve(Curve((20f, 499), (40f, 900)), out err));
      Assert.AreEqual(FanCurveEditError.RpmRange, err);
      Assert.IsFalse(FanCurveRules.IsValidCurve(Curve((40f, 500), (40f, 900)), out err));
      Assert.AreEqual(FanCurveEditError.TempOrder, err);
      Assert.IsFalse(FanCurveRules.IsValidCurve(Curve((41f, 500), (40f, 900)), out err));
      Assert.AreEqual(FanCurveEditError.TempOrder, err);
    }
  }
}
