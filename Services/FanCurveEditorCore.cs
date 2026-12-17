// FanCurveEditorCore.cs - 风扇曲线编辑状态机（无 WPF/硬件/配置依赖，供生产与测试共用）
// 约束：本文件不得引用 ConfigService / HardwareService / OmenHardware，保证测试可独立编译。
using System;
using System.Collections.Generic;
using System.Linq;

namespace OmenSuperHub.Services {
  internal enum FanCurveChannel { Cpu = 0, Gpu = 1, Fan3 = 2 }

  internal enum FanCurveEditError {
    None = 0,
    TempRange,
    TempOrder,
    RpmRange,
    MinPoints,
    MaxPoints,
    NoFreeTemp,
    InvalidCurve
  }

  internal sealed class FanCurveEditOutcome {
    public bool Changed;
    public bool Adjusted;
    public FanCurveEditError Error = FanCurveEditError.None;
    public bool Ok { get { return Error == FanCurveEditError.None; } }
    internal static FanCurveEditOutcome Fail(FanCurveEditError error) {
      return new FanCurveEditOutcome { Error = error };
    }
  }

  internal static class FanCurveRules {
    public const int MinTemp = 20;
    public const int MaxTemp = 105;
    public const int MinRpm = 500;
    public const int MaxRpm = 6400;
    public const int MinPoints = 2;
    public const int MaxPoints = 86;
    public const int MaxHistory = 100;

    public static int Clamp(int value, int min, int max) {
      if (value < min) return min;
      if (value > max) return max;
      return value;
    }

    public static List<(float temp, int rpm)> Clone(IEnumerable<(float temp, int rpm)> points) {
      var list = new List<(float temp, int rpm)>();
      if (points == null) return list;
      foreach (var p in points) list.Add(p);
      return list;
    }

    public static bool CurveEquals(IReadOnlyList<(float temp, int rpm)> a, IReadOnlyList<(float temp, int rpm)> b) {
      int countA = a == null ? 0 : a.Count;
      int countB = b == null ? 0 : b.Count;
      if (countA != countB) return false;
      for (int i = 0; i < countA; i++) {
        if (Math.Abs(a[i].temp - b[i].temp) > 0.0001f || a[i].rpm != b[i].rpm) return false;
      }
      return true;
    }

    public static bool IsIntegerTemp(float temp) {
      if (float.IsNaN(temp) || float.IsInfinity(temp)) return false;
      return Math.Abs(temp - (float)Math.Round(temp)) < 0.0001f;
    }

    public static bool IsValidCurve(IReadOnlyList<(float temp, int rpm)> points, out FanCurveEditError error) {
      error = FanCurveEditError.None;
      if (points == null || points.Count < MinPoints) { error = FanCurveEditError.MinPoints; return false; }
      if (points.Count > MaxPoints) { error = FanCurveEditError.MaxPoints; return false; }
      float prev = float.MinValue;
      for (int i = 0; i < points.Count; i++) {
        float t = points[i].temp;
        int r = points[i].rpm;
        if (!IsIntegerTemp(t) || t < MinTemp || t > MaxTemp) { error = FanCurveEditError.TempRange; return false; }
        if (r < MinRpm || r > MaxRpm) { error = FanCurveEditError.RpmRange; return false; }
        if (i > 0 && t <= prev) { error = FanCurveEditError.TempOrder; return false; }
        prev = t;
      }
      return true;
    }

    public static bool IsValidCurve(IReadOnlyList<(float temp, int rpm)> points) {
      FanCurveEditError err;
      return IsValidCurve(points, out err);
    }

    /// <summary>把已保存/默认曲线修正到编辑域；无法得到至少两个有效点时返回 null。</summary>
    public static List<(float temp, int rpm)> NormalizeForEditor(IEnumerable<(float temp, int rpm)> raw) {
      if (raw == null) return null;
      var sorted = raw.OrderBy(p => p.temp).ToList();
      var result = new List<(float temp, int rpm)>();
      foreach (var p in sorted) {
        if (float.IsNaN(p.temp) || float.IsInfinity(p.temp)) continue;
        int t = Clamp((int)Math.Round(p.temp), MinTemp, MaxTemp);
        if (result.Count > 0 && (int)result[result.Count - 1].temp >= t) continue;
        int r = Clamp(p.rpm, MinRpm, MaxRpm);
        result.Add((t, r));
      }
      return result.Count >= MinPoints ? result : null;
    }

    /// <summary>导入/分享码严格校验：整数温度 20-105、RPM 500-6400、至少两点、温度唯一。</summary>
    public static bool TryNormalizeImported(IEnumerable<(float temp, int rpm)> raw,
        out List<(float temp, int rpm)> normalized, out FanCurveEditError error) {
      normalized = null;
      error = FanCurveEditError.None;
      if (raw == null) { error = FanCurveEditError.MinPoints; return false; }
      var list = raw.ToList();
      if (list.Count < MinPoints) { error = FanCurveEditError.MinPoints; return false; }
      if (list.Count > MaxPoints) { error = FanCurveEditError.MaxPoints; return false; }
      var converted = new List<(float temp, int rpm)>();
      foreach (var p in list) {
        if (!IsIntegerTemp(p.temp)) { error = FanCurveEditError.TempRange; return false; }
        int t = (int)Math.Round(p.temp);
        if (t < MinTemp || t > MaxTemp) { error = FanCurveEditError.TempRange; return false; }
        if (p.rpm < MinRpm || p.rpm > MaxRpm) { error = FanCurveEditError.RpmRange; return false; }
        converted.Add((t, p.rpm));
      }
      converted.Sort((a, b) => a.temp.CompareTo(b.temp));
      for (int i = 1; i < converted.Count; i++) {
        if ((int)converted[i].temp == (int)converted[i - 1].temp) { error = FanCurveEditError.TempOrder; return false; }
      }
      normalized = converted;
      return true;
    }

    /// <summary>线性插值（与 FanCurveMath.InterpolatePoints 同式，越界取端点）。</summary>
    public static int Interpolate(IReadOnlyList<(float temp, int rpm)> points, float temperature) {
      if (points == null || points.Count == 0) return 0;
      if (float.IsNaN(temperature) || float.IsInfinity(temperature)) return 0;
      bool sorted = true;
      for (int i = 1; i < points.Count; i++) {
        if (points[i].temp < points[i - 1].temp) { sorted = false; break; }
      }
      IReadOnlyList<(float temp, int rpm)> data = points;
      if (!sorted) data = points.OrderBy(p => p.temp).ToList();
      var lower = data[0];
      var upper = data[data.Count - 1];
      for (int i = 0; i < data.Count; i++) {
        if (data[i].temp <= temperature) lower = data[i];
        if (data[i].temp > temperature) { upper = data[i]; break; }
      }
      if (lower.temp == upper.temp) return lower.rpm;
      return (int)(lower.rpm + (upper.rpm - lower.rpm) * (temperature - lower.temp) / (upper.temp - lower.temp));
    }
  }

  internal sealed class FanCurveSimulationState {
    public FanCurveChannel WorkingChannel;
    public bool Sync;
    public bool GpuDraftIgnored;
    public float CpuTemp;
    public float GpuTemp;
    public float MaxTemp;
    public float CpuCurveTemp;
    public float GpuCurveTemp;
    public float Fan3CurveTemp;
    public int CpuRpm;
    public int GpuRpm;
    public int Fan3Rpm;
    public bool HasWorkingPoint;
    public float WorkingTemp;
    public int WorkingRpm;
  }

  internal static class EditorCurveMaps {
    // 调用方持有曲线锁，只更新成功保存的通道。
    public static void Update(FanCurveSnapshot maps, FanCurveChannel channel, IReadOnlyList<(float temp, int rpm)> points) {
      if (channel == FanCurveChannel.Fan3) {
        Fan3CurvePolicy.Replace(maps.Fan3, points);
        return;
      }
      var target = channel == FanCurveChannel.Cpu ? maps.Cpu : maps.Gpu;
      target.Clear();
      foreach (var p in points) target[p.temp] = new List<int> { p.rpm, p.rpm };
    }
  }

  internal sealed class FanCurveApplyResult {
    public bool Success;
    public bool PresetChanged;
    public List<FanCurveChannel> Applied = new List<FanCurveChannel>();
    public Dictionary<FanCurveChannel, string> Errors = new Dictionary<FanCurveChannel, string>();
  }

  internal sealed class FanCurveEditorState {
    const int ChannelCount = 3;

    sealed class Snapshot {
      public List<(float temp, int rpm)>[] Draft;
      public int[] Selected;
    }

    sealed class PresetState {
      public string Key;
      public bool ThirdSaved;
      public List<(float temp, int rpm)>[] Saved;
      public List<(float temp, int rpm)>[] Draft;
      public int[] Selected;
      public List<Snapshot> Undo = new List<Snapshot>();
      public List<Snapshot> Redo = new List<Snapshot>();
      public Snapshot DragBefore;
      public int DragChannel = -1;
    }

    readonly Dictionary<string, PresetState> _presets = new Dictionary<string, PresetState>();
    public string ActivePresetKey { get; private set; }
    public FanCurveChannel ActiveChannel { get; private set; }

    public void EnsurePreset(string presetKey,
        IEnumerable<(float temp, int rpm)> cpuSaved,
        IEnumerable<(float temp, int rpm)> gpuSaved,
        IEnumerable<(float temp, int rpm)> fan3Saved) {
      if (string.IsNullOrEmpty(presetKey) || _presets.ContainsKey(presetKey)) return;
      var src = new[] { cpuSaved, gpuSaved, fan3Saved };
      bool thirdSaved = src[2] != null && src[2].Count() >= 2;
      if (!thirdSaved) src[2] = Fan3CurvePolicy.DefaultDraft();
      var saved = new List<(float temp, int rpm)>[ChannelCount];
      for (int ch = 0; ch < ChannelCount; ch++) {
        var normalized = FanCurveRules.NormalizeForEditor(src[ch]);
        saved[ch] = normalized ?? FanCurveRules.Clone(src[ch]);
      }
      var st = new PresetState {
        Key = presetKey,
        ThirdSaved = thirdSaved,
        Saved = saved,
        Draft = new List<(float temp, int rpm)>[ChannelCount],
        Selected = new int[ChannelCount]
      };
      for (int ch = 0; ch < ChannelCount; ch++) st.Draft[ch] = FanCurveRules.Clone(st.Saved[ch]);
      _presets[presetKey] = st;
      if (ActivePresetKey == null) ActivePresetKey = presetKey;
    }

    public bool HasPreset(string presetKey) {
      return !string.IsNullOrEmpty(presetKey) && _presets.ContainsKey(presetKey);
    }

    PresetState RequirePreset() {
      PresetState st;
      if (string.IsNullOrEmpty(ActivePresetKey) || !_presets.TryGetValue(ActivePresetKey, out st)) return null;
      return st;
    }

    public void ActivatePreset(string presetKey) {
      if (string.IsNullOrEmpty(presetKey) || !_presets.ContainsKey(presetKey)) return;
      if (!string.Equals(ActivePresetKey, presetKey, StringComparison.Ordinal)) CancelDrag();
      ActivePresetKey = presetKey;
    }

    public void ActivateChannel(FanCurveChannel channel) {
      if (ActiveChannel != channel) CancelDrag();
      ActiveChannel = channel;
    }

    public bool ThirdSaved => RequirePreset()?.ThirdSaved == true;
    public bool IsReady { get { return RequirePreset() != null; } }

    public IReadOnlyList<(float temp, int rpm)> Draft {
      get {
        var st = RequirePreset();
        return st == null ? null : st.Draft[(int)ActiveChannel];
      }
    }

    public IReadOnlyList<(float temp, int rpm)> Saved {
      get {
        var st = RequirePreset();
        return st == null ? null : st.Saved[(int)ActiveChannel];
      }
    }

    public IReadOnlyList<(float temp, int rpm)> GetDraft(string presetKey, FanCurveChannel channel) {
      PresetState st;
      if (string.IsNullOrEmpty(presetKey) || !_presets.TryGetValue(presetKey, out st)) return null;
      return st.Draft[(int)channel];
    }

    public IReadOnlyList<(float temp, int rpm)> GetSaved(string presetKey, FanCurveChannel channel) {
      PresetState st;
      if (string.IsNullOrEmpty(presetKey) || !_presets.TryGetValue(presetKey, out st)) return null;
      return st.Saved[(int)channel];
    }

    public List<(float temp, int rpm)> CloneDraft() {
      return FanCurveRules.Clone(Draft);
    }

    public int SelectedIndex {
      get {
        var st = RequirePreset();
        if (st == null) return 0;
        int ch = (int)ActiveChannel;
        int count = st.Draft[ch].Count;
        return FanCurveRules.Clamp(st.Selected[ch], 0, Math.Max(0, count - 1));
      }
    }

    public int SelectedIndexFor(string presetKey, FanCurveChannel channel) {
      PresetState st;
      if (string.IsNullOrEmpty(presetKey) || !_presets.TryGetValue(presetKey, out st)) return 0;
      int count = st.Draft[(int)channel].Count;
      return FanCurveRules.Clamp(st.Selected[(int)channel], 0, Math.Max(0, count - 1));
    }

    public int PointCount {
      get {
        var d = Draft;
        return d == null ? 0 : d.Count;
      }
    }

    public bool IsDirty(FanCurveChannel channel) {
      var st = RequirePreset();
      if (st == null) return false;
      return !FanCurveRules.CurveEquals(st.Draft[(int)channel], st.Saved[(int)channel]);
    }

    public bool IsDirty(string presetKey, FanCurveChannel channel) {
      PresetState st;
      if (string.IsNullOrEmpty(presetKey) || !_presets.TryGetValue(presetKey, out st)) return false;
      return !FanCurveRules.CurveEquals(st.Draft[(int)channel], st.Saved[(int)channel]);
    }

    public bool IsPresetDirty(string presetKey) {
      PresetState st;
      if (string.IsNullOrEmpty(presetKey) || !_presets.TryGetValue(presetKey, out st)) return false;
      for (int ch = 0; ch < ChannelCount; ch++) {
        if (!FanCurveRules.CurveEquals(st.Draft[ch], st.Saved[ch])) return true;
      }
      return false;
    }

    public bool IsCurrentPresetDirty { get { return IsPresetDirty(ActivePresetKey); } }

    public bool CanUndo {
      get {
        var st = RequirePreset();
        return st != null && st.Undo.Count > 0;
      }
    }

    public bool CanRedo {
      get {
        var st = RequirePreset();
        return st != null && st.Redo.Count > 0;
      }
    }

    public bool Select(int index) {
      var st = RequirePreset();
      if (st == null) return false;
      int ch = (int)ActiveChannel;
      int count = st.Draft[ch].Count;
      if (count == 0) return false;
      int clamped = FanCurveRules.Clamp(index, 0, count - 1);
      bool changed = st.Selected[ch] != clamped;
      st.Selected[ch] = clamped;
      return changed;
    }

    Snapshot Capture(PresetState st) {
      var snap = new Snapshot {
        Draft = new List<(float temp, int rpm)>[ChannelCount],
        Selected = new int[ChannelCount]
      };
      for (int ch = 0; ch < ChannelCount; ch++) {
        snap.Draft[ch] = FanCurveRules.Clone(st.Draft[ch]);
        snap.Selected[ch] = st.Selected[ch];
      }
      return snap;
    }

    void Restore(PresetState st, Snapshot snap) {
      for (int ch = 0; ch < ChannelCount; ch++) {
        st.Draft[ch] = FanCurveRules.Clone(snap.Draft[ch]);
        st.Selected[ch] = snap.Selected[ch];
      }
    }

    bool DraftsDiffer(Snapshot before, PresetState st) {
      for (int ch = 0; ch < ChannelCount; ch++) {
        if (!FanCurveRules.CurveEquals(before.Draft[ch], st.Draft[ch])) return true;
      }
      return false;
    }

    void Record(PresetState st, Snapshot before) {
      if (!DraftsDiffer(before, st)) return;
      st.Undo.Add(before);
      if (st.Undo.Count > FanCurveRules.MaxHistory) st.Undo.RemoveAt(0);
      st.Redo.Clear();
    }

    public bool BeginDrag() {
      var st = RequirePreset();
      if (st == null || st.DragChannel >= 0) return false;
      st.DragBefore = Capture(st);
      st.DragChannel = (int)ActiveChannel;
      return true;
    }

    public FanCurveEditOutcome DragTo(int requestedTemp, int requestedRpm, bool lockTemp, bool lockRpm) {
      var st = RequirePreset();
      if (st == null) return FanCurveEditOutcome.Fail(FanCurveEditError.InvalidCurve);
      int ch = (int)ActiveChannel;
      if (st.DragChannel != ch) {
        if (st.DragChannel >= 0) CancelDrag();
        BeginDrag();
      }
      var draft = st.Draft[ch];
      if (draft.Count == 0) return FanCurveEditOutcome.Fail(FanCurveEditError.InvalidCurve);
      int idx = FanCurveRules.Clamp(st.Selected[ch], 0, draft.Count - 1);
      st.Selected[ch] = idx;
      int curTemp = (int)draft[idx].temp;
      int curRpm = draft[idx].rpm;
      int lo = idx > 0 ? (int)draft[idx - 1].temp + 1 : FanCurveRules.MinTemp;
      int hi = idx < draft.Count - 1 ? (int)draft[idx + 1].temp - 1 : FanCurveRules.MaxTemp;
      bool adjusted = false;
      int newTemp = curTemp;
      int newRpm = curRpm;
      if (!lockTemp) {
        int t = FanCurveRules.Clamp(requestedTemp, lo, hi);
        if (t != requestedTemp) adjusted = true;
        newTemp = t;
      }
      if (!lockRpm) {
        int r = FanCurveRules.Clamp(requestedRpm, FanCurveRules.MinRpm, FanCurveRules.MaxRpm);
        if (r != requestedRpm) adjusted = true;
        newRpm = r;
      }
      bool changed = newTemp != curTemp || newRpm != curRpm;
      if (changed) draft[idx] = (newTemp, newRpm);
      return new FanCurveEditOutcome { Changed = changed, Adjusted = adjusted };
    }

    public bool EndDrag() {
      var st = RequirePreset();
      if (st == null || st.DragChannel < 0) return false;
      var before = st.DragBefore;
      st.DragBefore = null;
      st.DragChannel = -1;
      if (before == null) return false;
      bool changed = DraftsDiffer(before, st);
      Record(st, before);
      return changed;
    }

    public void CancelDrag() {
      var st = RequirePreset();
      if (st == null || st.DragChannel < 0) return;
      var before = st.DragBefore;
      st.DragBefore = null;
      st.DragChannel = -1;
      if (before != null) Restore(st, before);
    }

    public FanCurveEditOutcome StepSelected(int tempDelta, int rpmDelta) {
      var st = RequirePreset();
      if (st == null) return FanCurveEditOutcome.Fail(FanCurveEditError.InvalidCurve);
      int ch = (int)ActiveChannel;
      var draft = st.Draft[ch];
      if (draft.Count == 0) return FanCurveEditOutcome.Fail(FanCurveEditError.InvalidCurve);
      int idx = FanCurveRules.Clamp(st.Selected[ch], 0, draft.Count - 1);
      st.Selected[ch] = idx;
      int curTemp = (int)draft[idx].temp;
      int curRpm = draft[idx].rpm;
      int lo = idx > 0 ? (int)draft[idx - 1].temp + 1 : FanCurveRules.MinTemp;
      int hi = idx < draft.Count - 1 ? (int)draft[idx + 1].temp - 1 : FanCurveRules.MaxTemp;
      int wantTemp = curTemp + tempDelta;
      int wantRpm = curRpm + rpmDelta;
      int newTemp = FanCurveRules.Clamp(wantTemp, lo, hi);
      int newRpm = FanCurveRules.Clamp(wantRpm, FanCurveRules.MinRpm, FanCurveRules.MaxRpm);
      bool adjusted = newTemp != wantTemp || newRpm != wantRpm;
      if (newTemp == curTemp && newRpm == curRpm) {
        return new FanCurveEditOutcome { Adjusted = adjusted };
      }
      var before = Capture(st);
      draft[idx] = (newTemp, newRpm);
      Record(st, before);
      return new FanCurveEditOutcome { Changed = true, Adjusted = adjusted };
    }

    public FanCurveEditOutcome SetSelectedExact(int temp, int rpm) {
      var st = RequirePreset();
      if (st == null) return FanCurveEditOutcome.Fail(FanCurveEditError.InvalidCurve);
      int ch = (int)ActiveChannel;
      var draft = st.Draft[ch];
      if (draft.Count == 0) return FanCurveEditOutcome.Fail(FanCurveEditError.InvalidCurve);
      int idx = FanCurveRules.Clamp(st.Selected[ch], 0, draft.Count - 1);
      if (temp < FanCurveRules.MinTemp || temp > FanCurveRules.MaxTemp)
        return FanCurveEditOutcome.Fail(FanCurveEditError.TempRange);
      if (rpm < FanCurveRules.MinRpm || rpm > FanCurveRules.MaxRpm)
        return FanCurveEditOutcome.Fail(FanCurveEditError.RpmRange);
      if (idx > 0 && temp <= (int)draft[idx - 1].temp)
        return FanCurveEditOutcome.Fail(FanCurveEditError.TempOrder);
      if (idx < draft.Count - 1 && temp >= (int)draft[idx + 1].temp)
        return FanCurveEditOutcome.Fail(FanCurveEditError.TempOrder);
      if ((int)draft[idx].temp == temp && draft[idx].rpm == rpm)
        return new FanCurveEditOutcome();
      var before = Capture(st);
      draft[idx] = (temp, rpm);
      Record(st, before);
      return new FanCurveEditOutcome { Changed = true };
    }

    public FanCurveEditOutcome AddPoint(int? requestedTemp, int? requestedRpm) {
      var st = RequirePreset();
      if (st == null) return FanCurveEditOutcome.Fail(FanCurveEditError.InvalidCurve);
      int ch = (int)ActiveChannel;
      var draft = st.Draft[ch];
      if (draft.Count >= FanCurveRules.MaxPoints) return FanCurveEditOutcome.Fail(FanCurveEditError.MaxPoints);
      int selected = FanCurveRules.Clamp(st.Selected[ch], 0, Math.Max(0, draft.Count - 1));
      int preferred;
      if (requestedTemp.HasValue) {
        preferred = FanCurveRules.Clamp(requestedTemp.Value, FanCurveRules.MinTemp, FanCurveRules.MaxTemp);
      } else if (draft.Count == 0) {
        preferred = 50;
      } else {
        int t0 = (int)draft[selected].temp;
        if (selected + 1 < draft.Count && (int)draft[selected + 1].temp - t0 >= 2)
          preferred = (t0 + (int)draft[selected + 1].temp) / 2;
        else if (selected > 0 && t0 - (int)draft[selected - 1].temp >= 2)
          preferred = ((int)draft[selected - 1].temp + t0) / 2;
        else
          preferred = t0 + 1;
        preferred = FanCurveRules.Clamp(preferred, FanCurveRules.MinTemp, FanCurveRules.MaxTemp);
      }
      int chosen = -1;
      int bestDist = int.MaxValue;
      for (int t = FanCurveRules.MinTemp; t <= FanCurveRules.MaxTemp; t++) {
        bool used = false;
        for (int i = 0; i < draft.Count; i++) {
          if ((int)draft[i].temp == t) { used = true; break; }
        }
        if (used) continue;
        int dist = Math.Abs(t - preferred);
        if (dist < bestDist) { bestDist = dist; chosen = t; }
      }
      if (chosen < 0) return FanCurveEditOutcome.Fail(FanCurveEditError.NoFreeTemp);
      int rpm;
      if (requestedRpm.HasValue) {
        rpm = FanCurveRules.Clamp(requestedRpm.Value, FanCurveRules.MinRpm, FanCurveRules.MaxRpm);
      } else {
        int targetRpm = FanCurveRules.Interpolate(draft, chosen);
        rpm = (int)(Math.Round(targetRpm / 100.0) * 100);
        rpm = FanCurveRules.Clamp(rpm, FanCurveRules.MinRpm, FanCurveRules.MaxRpm);
      }
      var before = Capture(st);
      int insert = 0;
      while (insert < draft.Count && (int)draft[insert].temp < chosen) insert++;
      draft.Insert(insert, (chosen, rpm));
      st.Selected[ch] = insert;
      Record(st, before);
      return new FanCurveEditOutcome { Changed = true };
    }

    public FanCurveEditOutcome RemoveSelected() {
      var st = RequirePreset();
      if (st == null) return FanCurveEditOutcome.Fail(FanCurveEditError.InvalidCurve);
      int ch = (int)ActiveChannel;
      var draft = st.Draft[ch];
      if (draft.Count <= FanCurveRules.MinPoints) return FanCurveEditOutcome.Fail(FanCurveEditError.MinPoints);
      int idx = FanCurveRules.Clamp(st.Selected[ch], 0, draft.Count - 1);
      var before = Capture(st);
      draft.RemoveAt(idx);
      st.Selected[ch] = FanCurveRules.Clamp(idx, 0, draft.Count - 1);
      Record(st, before);
      return new FanCurveEditOutcome { Changed = true };
    }

    public bool Undo() {
      var st = RequirePreset();
      if (st == null || st.Undo.Count == 0) return false;
      var snap = st.Undo[st.Undo.Count - 1];
      st.Undo.RemoveAt(st.Undo.Count - 1);
      st.Redo.Add(Capture(st));
      if (st.Redo.Count > FanCurveRules.MaxHistory) st.Redo.RemoveAt(0);
      Restore(st, snap);
      return true;
    }

    public bool Redo() {
      var st = RequirePreset();
      if (st == null || st.Redo.Count == 0) return false;
      var snap = st.Redo[st.Redo.Count - 1];
      st.Redo.RemoveAt(st.Redo.Count - 1);
      st.Undo.Add(Capture(st));
      if (st.Undo.Count > FanCurveRules.MaxHistory) st.Undo.RemoveAt(0);
      Restore(st, snap);
      return true;
    }

    public bool DiscardPreset() {
      var st = RequirePreset();
      if (st == null || !IsPresetDirty(ActivePresetKey)) return false;
      CancelDrag();
      if (!IsPresetDirty(ActivePresetKey)) return false;
      var before = Capture(st);
      for (int ch = 0; ch < ChannelCount; ch++) {
        st.Draft[ch] = FanCurveRules.Clone(st.Saved[ch]);
        st.Selected[ch] = FanCurveRules.Clamp(st.Selected[ch], 0, Math.Max(0, st.Draft[ch].Count - 1));
      }
      Record(st, before);
      return true;
    }

    public FanCurveEditOutcome ReplaceCurrentDraft(IEnumerable<(float temp, int rpm)> raw) {
      List<(float temp, int rpm)> normalized;
      FanCurveEditError err;
      if (!FanCurveRules.TryNormalizeImported(raw, out normalized, out err))
        return FanCurveEditOutcome.Fail(err);
      var st = RequirePreset();
      if (st == null) return FanCurveEditOutcome.Fail(FanCurveEditError.InvalidCurve);
      int ch = (int)ActiveChannel;
      var before = Capture(st);
      st.Draft[ch] = normalized;
      st.Selected[ch] = FanCurveRules.Clamp(st.Selected[ch], 0, Math.Max(0, normalized.Count - 1));
      bool changed = DraftsDiffer(before, st);
      Record(st, before);
      return new FanCurveEditOutcome { Changed = changed };
    }

    /// <summary>
    /// 应用当前预设：先校验全部通道草稿，仅保存有变动的通道；预设已切走时拒绝错写。
    /// saveChannel 返回 null 表示成功，否则返回该通道错误文本；未成功通道草稿与基线保持不变。
    /// </summary>
    public FanCurveApplyResult Apply(string presetKey,
        Func<string, FanCurveChannel, List<(float temp, int rpm)>, string> saveChannel, bool enableThird = false) {
      var result = new FanCurveApplyResult();
      PresetState st;
      if (string.IsNullOrEmpty(presetKey) || !_presets.TryGetValue(presetKey, out st)) {
        result.Errors[FanCurveChannel.Cpu] = "preset missing";
        return result;
      }
      if (!string.Equals(ActivePresetKey, presetKey, StringComparison.Ordinal)) {
        result.PresetChanged = true;
        return result;
      }
      if (st.DragChannel >= 0) CancelDrag();
      bool invalid = false;
      for (int ch = 0; ch < ChannelCount; ch++) {
        FanCurveEditError err;
        if (!FanCurveRules.IsValidCurve(st.Draft[ch], out err)) {
          result.Errors[(FanCurveChannel)ch] = err.ToString();
          invalid = true;
        }
      }
      if (invalid) return result;
      for (int ch = 0; ch < ChannelCount; ch++) {
        var channel = (FanCurveChannel)ch;
        bool firstThird = enableThird && channel == FanCurveChannel.Fan3 && ActiveChannel == channel && !st.ThirdSaved;
        if (!firstThird && FanCurveRules.CurveEquals(st.Draft[ch], st.Saved[ch])) continue;
        if (!string.Equals(ActivePresetKey, presetKey, StringComparison.Ordinal)) {
          result.PresetChanged = true;
          for (int j = ch; j < ChannelCount; j++) {
            if (!FanCurveRules.CurveEquals(st.Draft[j], st.Saved[j]))
              result.Errors[(FanCurveChannel)j] = "preset changed";
          }
          break;
        }
        var points = FanCurveRules.Clone(st.Draft[ch]);
        string error = null;
        try {
          if (saveChannel != null) error = saveChannel(presetKey, channel, points);
          else error = "no writer";
        } catch (Exception ex) {
          error = ex.Message;
        }
        if (string.IsNullOrEmpty(error)) {
          if (!FanCurveRules.CurveEquals(st.Draft[ch], points)) {
            result.Errors[channel] = "changed during apply";
          } else {
            st.Saved[ch] = FanCurveRules.Clone(points);
            if (channel == FanCurveChannel.Fan3) st.ThirdSaved = true;
            result.Applied.Add(channel);
          }
        } else {
          result.Errors[channel] = error;
        }
      }
      result.Success = !result.PresetChanged && result.Errors.Count == 0;
      return result;
    }

    public FanCurveSimulationState Simulate(string presetKey, FanCurveChannel workingChannel,
        float cpuTemp, float gpuTemp, bool sync) {
      var state = new FanCurveSimulationState {
        Sync = sync,
        WorkingChannel = workingChannel,
        CpuTemp = cpuTemp,
        GpuTemp = gpuTemp,
        MaxTemp = Math.Max(cpuTemp, gpuTemp)
      };
      PresetState st;
      if (string.IsNullOrEmpty(presetKey) || !_presets.TryGetValue(presetKey, out st)) return state;
      float max = state.MaxTemp;
      float cpuCurveTemp = sync ? max : cpuTemp;
      float gpuCurveTemp = sync ? max : gpuTemp;
      state.CpuCurveTemp = cpuCurveTemp;
      state.GpuCurveTemp = gpuCurveTemp;
      state.Fan3CurveTemp = max;
      state.CpuRpm = FanCurveRules.Interpolate(st.Draft[0], cpuCurveTemp);
      state.GpuRpm = sync
          ? FanCurveRules.Interpolate(st.Draft[0], max)
          : FanCurveRules.Interpolate(st.Draft[1], gpuCurveTemp);
      state.Fan3Rpm = FanCurveRules.Interpolate(st.Draft[2], max);
      state.GpuDraftIgnored = sync;
      if (workingChannel == FanCurveChannel.Cpu) {
        state.HasWorkingPoint = true;
        state.WorkingTemp = cpuCurveTemp;
        state.WorkingRpm = state.CpuRpm;
      } else if (workingChannel == FanCurveChannel.Gpu) {
        if (!sync) {
          state.HasWorkingPoint = true;
          state.WorkingTemp = gpuTemp;
          state.WorkingRpm = state.GpuRpm;
        }
      } else {
        state.HasWorkingPoint = true;
        state.WorkingTemp = max;
        state.WorkingRpm = state.Fan3Rpm;
      }
      return state;
    }
  }
}
