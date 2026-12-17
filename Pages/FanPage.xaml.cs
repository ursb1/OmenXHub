// FanPage.cs - 风扇控制页面
// 风扇模式/灵敏度/曲线选择，自定义风扇曲线编辑，自动保护和除尘功能
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using OmenSuperHub.Services;
using OmenSuperHub.Utils;
using static OmenSuperHub.OmenHardware;

namespace OmenSuperHub.Pages {
  public partial class FanPage : System.Windows.Controls.Page {
    const double CurvePadL = 48, CurvePadR = 18, CurvePadT = 20, CurvePadB = 28;

    bool _loading;
    bool _optionsBuilt;
    int _initRpm;
    string _currentPresetKey = "GpuPriority";
    readonly FanCurveEditorState _curveEditor = new FanCurveEditorState();

    // 页面级模拟温度：只做草稿插值预览，不写 ConfigService/硬件。
    float _simCpuTemp = 56f, _simGpuTemp = 48f;

    bool _curveDragging, _dragMoved;
    Point _dragStart;
    double _dragTemp, _dragRpm;
    TextBlock _sameCurveNote;
    int _curveHover = -1;
    bool _curveNarrow;
    bool _curveResponsiveInit;
    bool _updatingCurveList;

    sealed class CurveRowRefs {
      public ListBoxItem Item;
      public TextBlock Temp;
      public TextBlock Rpm;
    }

    sealed class CurveVisuals {
      public bool HasPlot;
      public double L, R, T, B;
      public Polyline MainLine;
      public Polyline CompareLine;
      public List<Ellipse> Points = new List<Ellipse>();
      public List<Ellipse> HoverRings = new List<Ellipse>();
      public Ellipse SelectedRing;
      public Border CalloutBorder;
      public TextBlock CalloutText;
      public Line GuideV;
      public Line GuideH;
      public Line WorkingV;
      public Line WorkingH;
      public Ellipse WorkingOuter;
      public Ellipse WorkingInner;
    }

    CurveVisuals _curveVisuals;
    readonly List<CurveRowRefs> _curveRows = new List<CurveRowRefs>();
    FanCurveSimulationState _curveSimulation;

    public FanPage() {
      try { InitializeComponent(); } catch (Exception ex) {
        DialogHelper.Info("FanPage Init: " + ex.GetType().Name + "\n" + ex.Message + "\n" + (ex.InnerException?.Message ?? ""));
      }
      FanCurveCanvas.SizeChanged += (s, e) => { if (IsLoaded && _curveEditor.IsReady) RenderCurveCanvas(); };
      Loaded += FanPage_Loaded;
      Unloaded += FanPage_Unloaded;
      PreviewKeyDown += FanPage_PreviewKeyDown;
      CurveSimCpuSlider.ValueChanged += CurveSimSlider_ValueChanged;
      CurveSimGpuSlider.ValueChanged += CurveSimSlider_ValueChanged;
      _fan3Timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
      _fan3Timer.Tick += (s, e) => {
        if (Window.GetWindow(this)?.IsVisible != true) return;
        UpdateFan3RpmText();
      };
    }

    readonly System.Windows.Threading.DispatcherTimer _fan3Timer;

    // ponytail: 第三扇显示行 —— 仅 IsThreeFan() 时可见;DebugShowAllUi 开启后双风机也强制
    // 显示(带 DEBUG 标注),用于无三扇机预览/排错 UI(与 PerfPage 强显卡片同款开关)。
    void UpdateFan3RpmText() {
      if (Fan3RpmText == null) return;
      bool is3 = OmenHardware.IsThreeFan();
      bool debugForce = ConfigService.DebugShowAllUi && !is3;
      Fan3RpmText.Visibility = (is3 || debugForce) ? Visibility.Visible : Visibility.Collapsed;
      if (!is3 && !debugForce) return;
      int lv = HardwareService.FanSpeedNow.Count > 2 ? HardwareService.FanSpeedNow[2] : -1;
      string prefix = debugForce ? "[DEBUG] " : "";
      // 双风机第 3 路 level 恒 -1(EC 不回),DEBUG 态按当前 CPU/GPU 均值模拟固件跟随行为。
      if (lv < 0) {
        int simLv = (int)Math.Round(
          (HardwareService.FanSpeedNow[0] + HardwareService.FanSpeedNow[1]) / 2.0);
        if (simLv < 0) { Fan3RpmText.Text = prefix + Strings.Fan3FollowLabel; return; }
        Fan3RpmText.Text = $"{prefix}{Strings.Fan3FollowRpm((simLv * 100).ToString())}";
        return;
      }
      Fan3RpmText.Text = $"{prefix}{Strings.Fan3FollowRpm((lv * 100).ToString())}";
    }

    void FanPage_Unloaded(object sender, RoutedEventArgs e) {
      PresetManager.OnPresetChanged -= OnPresetChanged;
      _fan3Timer?.Stop();
      _curveDragging = false;
      _curveHover = -1;
      if (FanCurveCanvas.IsMouseCaptured) FanCurveCanvas.ReleaseMouseCapture();
      _curveEditor.CancelDrag();
      FanCurveCanvas.Children.Clear();
      _curveVisuals = null;
      _curveRows.Clear();
      if (CurvePointList != null) CurvePointList.Items.Clear();
    }

    void OnPresetChanged(string preset) {
      // ponytail: dynamic — find index by tag in combo items
      int idx = -1;
      for (int i = 0; i < cbxFanPreset.Items.Count; i++) {
        if (cbxFanPreset.Items[i] is ComboBoxItem item && item.Tag as string == preset) { idx = i; break; }
      }
      if (idx >= 0 && cbxFanPreset.SelectedIndex != idx) {
        _loading = true;
        cbxFanPreset.SelectedIndex = idx;
        _loading = false;
      }
      // ponytail: keep _currentPresetKey in sync regardless of fan mode — previously
      // this was only set in the mode==2 branch, so editing a curve while the fan
      // was in mode 0/1/3 saved to a stale key (often the bogus "balanced").
      // fan mode is part of the preset snapshot (FanControl/FanTable), so when the
      // preset changes we also re-sync FanModeCombo from ConfigService.
      _currentPresetKey = preset;
      if (_curveEditor.HasPreset(preset)) _curveEditor.ActivatePreset(preset);
      if (!IsLoaded) return;
      // re-sync fan mode combo from the freshly-applied ConfigService values so the
      // UI reflects the preset's FanControl/FanTable (Extreme→酷冷, LightUse→静音, 自定义→it stored that).
      // ALSO apply the fan configuration to hardware immediately — without this,
      // changing presets only scheduled it on a ThreadPool work item and the
      // fan could lag one cycle or silently stay at the old level.
      _loading = true;
      LoadConfigState();
      UpdateFanModeUI();
      _loading = false;
      ApplyPresetFanConfig();
      // only the curve workspace (mode 3 = 自定义曲线) shows preset curves;
      // modes 0=静音/1=降温/2=平衡/4=手动 have no UI surface for per-preset curve files.
      if (FanModeCombo.SelectedIndex != 3) return;
      LoadPresetCurvePoints(_currentPresetKey);
    }

    // ponytail: synced to PerfPage — use PresetManager.EnumerateAllPresets. Upgrade path = share via PresetManager.
    void RefreshPresetList() {
      string current = ConfigService.Preset;
      if (string.IsNullOrEmpty(current)) current = "GpuPriority";
      cbxFanPreset.Items.Clear();
      var all = PresetManager.EnumerateAllPresets();
      int idx = -1;
      for (int i = 0; i < all.Count; i++) {
        var (display, key) = all[i];
        cbxFanPreset.Items.Add(new ComboBoxItem { Content = display, Tag = key });
        if (key == current) idx = i;
      }
      _loading = true;
      cbxFanPreset.SelectedIndex = idx >= 0 ? idx : 1;
      _loading = false;
    }

    void cbxFanPreset_SelectionChanged(object sender, SelectionChangedEventArgs e) {
      if (_loading) return;
      var item = cbxFanPreset.SelectedItem as ComboBoxItem;
      if (item == null) return;
      string preset = item.Tag as string;
      if (string.IsNullOrEmpty(preset)) return;
      try {
        PresetManager.SwitchPreset(preset);
        if (Application.Current.MainWindow is Views.MainWindow mainWindow)
          mainWindow.ApplyPresetHardware();
      } catch (Exception ex) { System.Diagnostics.Debug.WriteLine("cbxFanPreset_SelectionChanged: " + ex.Message); }
    }

    private void FanPage_Loaded(object sender, RoutedEventArgs e) {
      try {
      PresetManager.OnPresetChanged -= OnPresetChanged;
      PresetManager.OnPresetChanged += OnPresetChanged;
      // ponytail: 第三扇显示 —— Loaded 时先刷一拍并启 2s timer(仅三扇机可见该行)。
      UpdateFan3RpmText();
      _fan3Timer?.Start();
      // ponytail: 三扇机显示第三扇曲线 tab(双扇机 Collapsed);DebugShowAllUi 开启后
      // 双风机也强显,与 UpdateFan3RpmText 同款开关 —— 编辑/保存走 Fan3TempFanMap 与
      // custom_<preset>_fan3.txt,不碰硬件;下发仍由 TrayService IsThreeFan() 门控。
      if ((OmenHardware.IsThreeFan() || ConfigService.DebugShowAllUi)
          && FanCurveSel.Items.Count > 2
          && FanCurveSel.Items[2] is System.Windows.Controls.ComboBoxItem fan3Item)
        fan3Item.Visibility = Visibility.Visible;
      if (!_optionsBuilt) { BuildFanRpmOptions(); _optionsBuilt = true; }
      RefreshPresetList();
      // ponytail: 必须在 LoadConfigState 之前同步 _currentPresetKey，
      // 否则 smart 参数会用默认值 "GpuPriority" 加载，与当前实际预设脱钩。
      _currentPresetKey = ConfigService.Preset;
      if (_curveEditor.HasPreset(_currentPresetKey)) _curveEditor.ActivatePreset(_currentPresetKey);
      _loading = true;
      LoadConfigState();
      UpdateFanModeUI();
      if (FanModeCombo.SelectedIndex == 3) {
        LoadPresetCurvePoints(_currentPresetKey);
      }
      if (_initRpm > 0) { SelectRpmComboItem(_initRpm); FanRpmSlider.Value = _initRpm; }
      else FanRpmSlider.Value = 2500;
      _loading = false;
      UpdateCurveResponsiveLayout(CurveBodyGrid.ActualWidth);
      if (FanCurveCard.Visibility == Visibility.Visible) RefreshCurveSimulation();
      } catch (Exception ex) {
        DialogHelper.Info("FanPage error: " + ex.GetType().Name + "\n" + ex.Message + "\n" + (ex.InnerException?.Message ?? ""));
      }
    }

    FanCurveChannel ChannelFromCombo() {
      int index = FanCurveSel == null ? 0 : FanCurveSel.SelectedIndex;
      if (index == 1) return FanCurveChannel.Gpu;
      if (index == 2) return FanCurveChannel.Fan3;
      return FanCurveChannel.Cpu;
    }

    static string ChannelDisplayLabel(FanCurveChannel channel) {
      if (channel == FanCurveChannel.Gpu) return Strings.FanCurveGPULabel;
      if (channel == FanCurveChannel.Fan3) return Strings.FanCurveFan3Label;
      return Strings.FanCurveCPULabel;
    }

    static FanCurveChannel CompareChannel(FanCurveChannel channel) {
      return channel == FanCurveChannel.Cpu ? FanCurveChannel.Gpu : FanCurveChannel.Cpu;
    }

    bool Fan3CurveSupported() {
      return FanCurveSel != null && FanCurveSel.Items.Count > 2
          && FanCurveSel.Items[2] is ComboBoxItem item && item.Visibility == Visibility.Visible;
    }

    List<(float temp, int rpm)> SafeEditorCurve(IEnumerable<(float temp, int rpm)> saved,
        IEnumerable<(float temp, int rpm)> fallback) {
      var normalized = FanCurveRules.NormalizeForEditor(saved);
      if (normalized != null && FanCurveRules.IsValidCurve(normalized)) return normalized;
      var fb = FanCurveRules.NormalizeForEditor(fallback);
      if (fb != null && FanCurveRules.IsValidCurve(fb)) return fb;
      return new List<(float temp, int rpm)> { (20f, 600), (100f, 6000) };
    }

    void EnsureEditorPreset(string presetKey, List<(float temp, int rpm)> cpu,
        List<(float temp, int rpm)> gpu, List<(float temp, int rpm)> fan3) {
      if (string.IsNullOrEmpty(presetKey) || _curveEditor.HasPreset(presetKey)) return;
      var defaults = FanService.GetDefaultPresetCurve(presetKey);
      var cpuFallback = defaults.cpu.Select(p => (p.temp, p.rpm)).ToList();
      var gpuFallback = defaults.gpu.Select(p => (p.temp, p.rpm)).ToList();
      var fan3Fallback = Fan3CurvePolicy.DefaultDraft();
      _curveEditor.EnsurePreset(presetKey,
        SafeEditorCurve(cpu, cpuFallback),
        SafeEditorCurve(gpu, gpuFallback),
        fan3 == null || fan3.Count < 2 ? null : SafeEditorCurve(fan3, fan3Fallback));
    }

    void EnsureEditorForCurrentPreset() {
      if (string.IsNullOrEmpty(_currentPresetKey) || _curveEditor.HasPreset(_currentPresetKey)) return;
      var cpu = FanService.LoadPresetCurve(_currentPresetKey, false);
      var gpu = FanService.LoadPresetCurve(_currentPresetKey, true);
      var fan3 = FanService.LoadPresetCurve(_currentPresetKey, false, fan3: true);
      EnsureEditorPreset(_currentPresetKey, cpu, gpu, fan3);
      _curveEditor.ActivatePreset(_currentPresetKey);
    }

    void LoadPresetCurvePoints(string presetKey) {
      if (string.IsNullOrEmpty(presetKey)) return;
      if (_curveDragging) FinishCurveDrag(true);
      // 运行时查表仅由已保存文件/默认值加载，不重放页面草稿。
      var loaded = FanService.ApplyPresetCurve(presetKey);
      var fan3 = FanService.LoadPresetCurve(presetKey, false, fan3: true);
      EnsureEditorPreset(presetKey, loaded.cpu, loaded.gpu, fan3);
      _curveEditor.ActivatePreset(presetKey);
      _curveEditor.ActivateChannel(ChannelFromCombo());
      _currentPresetKey = presetKey;
      _curveHover = -1;
      RenderCurveEditor(true);
    }

    void LoadConfigState() {
      try {
      string fc = ConfigService.FanControl;
      if (fc == "smart" || fc == "custom") FanModeCombo.SelectedIndex = 3;
      else if (fc == "" || fc == "auto" || fc == "silent" || fc == "cool" || fc == "balanced") {
        // FanModeCombo 现映射 5 档: 0=静音 / 1=降温 / 2=平衡 / 3=自定义曲线 / 4=手动。
        // 平衡档对应 FanTable=="balanced"，是 GpuPriority 等内置预设的默认曲线。
        switch (ConfigService.FanTable) {
          case "cool": FanModeCombo.SelectedIndex = 1; break;
          case "balanced": FanModeCombo.SelectedIndex = 2; break;
          default: FanModeCombo.SelectedIndex = 0; break; // silent / 空
        }
      } else if (fc.Contains(" RPM")) {
        FanModeCombo.SelectedIndex = 4;
        _initRpm = FanService.ParseFanRpm(fc);
        FanRpmSlider.Value = _initRpm;
      } else if (fc.EndsWith("%")) {
        FanModeCombo.SelectedIndex = 4;
        _initRpm = FanService.ParseFanRpm(fc);
        FanRpmSlider.Value = _initRpm;
      } else {
        FanModeCombo.SelectedIndex = 4;
        _initRpm = 2500;
        FanRpmSlider.Value = _initRpm;
      }
      switch (ConfigService.TempSensitivity) {
        case "realtime": SensitivityCombo.SelectedIndex = 0; break;
        case "high": SensitivityCombo.SelectedIndex = 1; break;
        case "medium": SensitivityCombo.SelectedIndex = 2; break;
        case "low": SensitivityCombo.SelectedIndex = 3; break;
        default: SensitivityCombo.SelectedIndex = 2; break;
      }
      AutoFanProtectToggle.IsChecked = ConfigService.AutoFanProtect == "on";
      FanSyncToggle.IsChecked = ConfigService.FanSync;
      IrFanCurveToggle.IsChecked = ConfigService.UseIrForFanCurve;
      SmartIdleLambdaToggle.IsChecked = ConfigService.SmartFanIdleLambda;
      // ponytail: smart 参数按预设从 FanCurves/custom_<preset>_smart.txt 加载。
      // 文件不存在时保留 ConfigService 字段当前值（继承上一预设，对齐 EnsurePresetCurveFile 的克隆语义）。
      var sp = FanService.LoadPresetSmartParams(_currentPresetKey);
      if (sp.HasValue) {
        ConfigService.SmartFanEmaAlpha = sp.Value.emaAlpha;
        ConfigService.SmartFanStepDownRate = sp.Value.stepDown;
        ConfigService.SmartFanHysteresis = sp.Value.hysteresis;
      }
      float ea = ConfigService.SmartFanEmaAlpha;
      int eaIdx = ea <= 0.15f ? 0 : ea <= 0.4f ? 1 : 2;
      SmartEmaAlphaCombo.SelectedIndex = eaIdx;
      int sd = ConfigService.SmartFanStepDownRate;
      SmartStepDownCombo.SelectedIndex = sd <= 100 ? 0 : sd <= 300 ? 1 : sd <= 500 ? 2 : 3;
      float hy = ConfigService.SmartFanHysteresis;
      SmartHysteresisCombo.SelectedIndex = hy <= 0.2f ? 0 : hy <= 0.5f ? 1 : 2;
      // ponytail: 除尘卡显隐接入 —— 原先 XAML Collapsed 后从未被任何代码置 Visible,
      // 功能等于"藏在代码里"。按能力探测显示(legacy 或标准 CleanCreek 任一支持即可);
      // DebugShowAllUi 开启后强制显示以利无能力机型预览/排错(与 PerfPage 强显卡片同款);
      // 三扇机在描述里注明第三扇也参与逆转。
      bool cleanSupported = OmenHardware.IsLegacyCleanCreekSupported() || OmenHardware.IsCleanCreekSupported();
      if (cleanSupported && OmenHardware.IsThreeFan())
        CleanCreekDesc.Text = Strings.DustCleanDesc + " " + Strings.DustCleanFan3Note;
      if (ConfigService.DebugShowAllUi) {
        CleanCreekCard.Visibility = Visibility.Visible;
        if (!cleanSupported) {
          // 能力探测不通过的机器:DEBUG 强显但标注不可用,按钮点了会走 Unsupported 提示分支。
          CleanCreekDesc.Text = Strings.DustCleanDesc + " [DEBUG] " + Strings.CleanCreekUnsupported;
        }
      } else {
        CleanCreekCard.Visibility = cleanSupported ? Visibility.Visible : Visibility.Collapsed;
      }
      } catch { }
    }

    void UpdateFanModeUI() {
      int mode = FanModeCombo.SelectedIndex;
      bool isSmartCurve = mode == 3;
      bool isManual = mode == 4;
      bool isAuto = (mode == 0 || mode == 1 || mode == 2); // 静音/降温/平衡 都走温度敏感自动档
      FanCurveCard.Visibility = isSmartCurve ? Visibility.Visible : Visibility.Collapsed;
      SmartFanCard.Visibility = isSmartCurve ? Visibility.Visible : Visibility.Collapsed;
      ManualControlCard.Visibility = isManual ? Visibility.Visible : Visibility.Collapsed;
      TempSensCard.Visibility = isAuto ? Visibility.Visible : Visibility.Collapsed;
    }

    void FanMode_SelectionChanged(object s, SelectionChangedEventArgs e) {
      if (_loading) return;
      // 先递增版本再发布新配置：在途旧 tick 不得跨版本提交。
      TrayService.NotifyFanConfigChanged();
      int mode = FanModeCombo.SelectedIndex;
      if (mode == 0) {
        ConfigService.FanControl = "";
        ConfigService.FanTable = "silent";
      } else if (mode == 1) {
        ConfigService.FanControl = "";
        ConfigService.FanTable = "cool";
      } else if (mode == 2) {
        ConfigService.FanControl = "";
        ConfigService.FanTable = "balanced";
      } else if (mode == 3) {
        ConfigService.FanControl = "smart";
        // ponytail: ApplyPresetCurve (called by LoadPresetCurvePoints below) is the sole
        // curve source. The old LoadFanConfig(cool/silent.txt) here only pre-stuffed the
        // maps with the wrong curve for a couple ticks before LoadPresetCurvePoints cleared
        // them — pure noise + startup skitter. InitSmartFanState is still needed to reset EMA.
        _currentPresetKey = ConfigService.Preset;
        // ponytail: 切到 mode 3 时先重新加载该预设的 smart 参数，再用对应 EmaAlpha 初始化 EMA。
        var sp = FanService.LoadPresetSmartParams(_currentPresetKey);
        if (sp.HasValue) {
          ConfigService.SmartFanEmaAlpha = sp.Value.emaAlpha;
          ConfigService.SmartFanStepDownRate = sp.Value.stepDown;
          ConfigService.SmartFanHysteresis = sp.Value.hysteresis;
        }
        FanService.InitSmartFanState(ConfigService.SmartFanEmaAlpha);
        LoadPresetCurvePoints(_currentPresetKey);
      } else if (mode == 4) {
        // ponytail: parse existing FanControl for the current manual RPM instead of
        // hardcoding 2500 — otherwise switching back to manual mode always resets
        // the slider to 2500, regardless of what the user set before or what the
        // current preset stores.
        int rpm = FanService.ParseFanRpm(ConfigService.FanControl);
        ConfigService.FanControl = rpm + " RPM";
        _initRpm = rpm;
      }
      _loading = true;
      if (_initRpm > 0) {
        FanRpmSlider.Value = _initRpm;
        _initRpm = 0;
      }
      UpdateFanModeUI();
      _loading = false;
      ConfigService.Save("FanControl");
      ConfigService.Save("FanTable");
      // 模式切换只改配置与曲线，硬件下发统一走 ApplyFanSelection：
      // 保护期间仍取 max，心跳/固定档切换不会产生低档瞬写。
      if (mode == 0) {
        Views.OsdWindow.ShowFanModeOsd("silent");
        FanService.LoadFanConfig("silent.txt");
      } else if (mode == 1) {
        Views.OsdWindow.ShowFanModeOsd("cool");
        FanService.LoadFanConfig("cool.txt");
      } else if (mode == 2) {
        Views.OsdWindow.ShowFanModeOsd("balanced");
        FanService.LoadFanConfig("balanced.txt");
      } else if (mode == 3) {
        Views.OsdWindow.ShowFanModeOsd("smart");
        // 运行时曲线表已由 LoadPresetCurvePoints→ApplyPresetCurve 按已保存值加载，不重放草稿。
      } else if (mode == 4) {
        Views.OsdWindow.ShowFanModeOsd(ConfigService.FanControl);
      }
      TrayService.ApplyFanSelection();
      // ponytail: 内置预设的风扇档(含手动/固定 RPM)是临时绑定,不持久化到预设子键——
      // 切走/重启回到预设 FanTable 默认(Extreme=cool/GpuPriority=balanced/LightUse=silent)。
      // 只有自定义预设才完整绑定并保存风扇配置(SaveCustomPreset 写 JSON)。
      if (PresetManager.IsCustom(ConfigService.Preset)) {
        PresetManager.SaveCustomPreset(ConfigService.Preset);
      }
    }

    void Sensitivity_SelectionChanged(object s, SelectionChangedEventArgs e) {
      if (_loading) return;
      string[] vals = { "realtime", "high", "medium", "low" };
      int idx = SensitivityCombo.SelectedIndex;
      if (idx < 0) return;
      string val = vals[idx];
      ConfigService.TempSensitivity = val;
      ConfigService.Save("TempSensitivity");
      switch (val) {
        case "realtime": HardwareService.RespondSpeed = 1; break;
        case "high": HardwareService.RespondSpeed = 0.4f; break;
        case "medium": HardwareService.RespondSpeed = 0.1f; break;
        case "low": HardwareService.RespondSpeed = 0.04f; break;
      }
    }

    void AutoFanProtectToggle_Changed(object sender, RoutedEventArgs e) {
      ConfigService.AutoFanProtect = AutoFanProtectToggle.IsChecked == true ? "on" : "off";
      ConfigService.Save("AutoFanProtect");
      // When turning off, do NOT call ResetAutoProtect() here — that would clear
      // saved fan/GPU state before the timer can restore it. The timer's restore
      // logic detects fanProtectOn==false and unwinds the active session naturally.
    }

    void FanSyncToggle_Changed(object sender, RoutedEventArgs e) {
      ConfigService.FanSync = FanSyncToggle.IsChecked == true;
      ConfigService.Save("FanSync");
      // 同步模式改变后立即按新输入重算，不沿用旧 EMA/迟滞参考。
      FanService.InitSmartFanState(ConfigService.SmartFanEmaAlpha);
      if (IsLoaded && CurveSimCpuRpmText != null) {
        RefreshCurveSimulation();
        RenderCurveLegend();
      }
    }

    void IrFanCurveToggle_Changed(object sender, RoutedEventArgs e) {
      ConfigService.UseIrForFanCurve = IrFanCurveToggle.IsChecked == true;
      ConfigService.Save("UseIrForFanCurve");
      FanService.InitSmartFanState(ConfigService.SmartFanEmaAlpha);
    }

    void SmartIdleLambdaToggle_Changed(object sender, RoutedEventArgs e) {
      ConfigService.SmartFanIdleLambda = SmartIdleLambdaToggle.IsChecked == true;
      ConfigService.Save("SmartFanIdleLambda");
    }

    void SmartEmaAlpha_Changed(object s, SelectionChangedEventArgs e) {
      if (_loading) return;
      float[] vals = { 0.1f, 0.3f, 0.5f };
      int idx = SmartEmaAlphaCombo.SelectedIndex;
      if (idx >= 0) {
        ConfigService.SmartFanEmaAlpha = vals[idx];
        FanService.InitSmartFanState(ConfigService.SmartFanEmaAlpha);
        FanService.SavePresetSmartParams(_currentPresetKey, ConfigService.SmartFanEmaAlpha, ConfigService.SmartFanStepDownRate, ConfigService.SmartFanHysteresis);
      }
    }

    void SmartStepDown_Changed(object s, SelectionChangedEventArgs e) {
      if (_loading) return;
      int[] vals = { 100, 300, 500, 1000 };
      int idx = SmartStepDownCombo.SelectedIndex;
      if (idx >= 0) {
        ConfigService.SmartFanStepDownRate = vals[idx];
        FanService.SavePresetSmartParams(_currentPresetKey, ConfigService.SmartFanEmaAlpha, ConfigService.SmartFanStepDownRate, ConfigService.SmartFanHysteresis);
      }
    }

    void SmartHysteresis_Changed(object s, SelectionChangedEventArgs e) {
      if (_loading) return;
      float[] vals = { 0.2f, 0.5f, 1.0f };
      int idx = SmartHysteresisCombo.SelectedIndex;
      if (idx >= 0) {
        ConfigService.SmartFanHysteresis = vals[idx];
        FanService.SavePresetSmartParams(_currentPresetKey, ConfigService.SmartFanEmaAlpha, ConfigService.SmartFanStepDownRate, ConfigService.SmartFanHysteresis);
      }
    }

    void BuildFanRpmOptions() {
      FanRpmCombo.Items.Clear();
      int[] rpms = { 1500, 2000, 2500, 3000, 3500, 4000, 4500, 5000, 5500, 6000 };
      foreach (int r in rpms)
        FanRpmCombo.Items.Add(new ComboBoxItem { Content = r + " RPM", Tag = r });
    }

    void FanRpmCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) {
      if (_loading) return;
      if (FanModeCombo.SelectedIndex != 4) return;
      _loading = true;
      var item = FanRpmCombo.SelectedItem as ComboBoxItem;
      if (item == null) { _loading = false; return; }
      int rpm = (int)item.Tag;
      FanRpmSlider.Value = rpm;
      TrayService.NotifyFanConfigChanged();
      ConfigService.FanControl = rpm + " RPM";
      ConfigService.Save("FanControl");
      TrayService.ApplyFanSelection();
      // ponytail: 内置预设的手动 RPM 不持久化到预设子键(临时绑定,切走/重启回 FanTable 默认);
      // 仅自定义预设完整绑定风扇配置。
      if (PresetManager.IsCustom(ConfigService.Preset)) {
        PresetManager.SaveCustomPreset(ConfigService.Preset);
      }
      _loading = false;
    }

    void FanRpmNum_ValueChanged(object s, RoutedEventArgs e) {
      if (_loading) return;
      if (FanModeCombo.SelectedIndex != 4) return;
      _loading = true;
      double? val = FanRpmNum.Value;
      if (val == null || val < 500 || val > 6000) { _loading = false; return; }
      int rpm = (int)val;
      TrayService.NotifyFanConfigChanged();
      ConfigService.FanControl = rpm + " RPM";
      ConfigService.Save("FanControl");
      TrayService.ApplyFanSelection();
      SelectComboItem(FanRpmCombo, rpm + " RPM");
      // ponytail: 与 FanRpmCombo_SelectionChanged 一致 —— 内置预设手动不持久化,仅自定义预设绑定。
      if (PresetManager.IsCustom(ConfigService.Preset)) {
        PresetManager.SaveCustomPreset(ConfigService.Preset);
      }
      _loading = false;
    }

    // ── 曲线编辑器（状态机在 FanCurveEditorCore；本页负责 UI、绘制与显式应用边界）──

    void UpdateChannelComboText() {
      if (FanCurveSel == null) return;
      for (int i = 0; i < FanCurveSel.Items.Count && i < 3; i++) {
        var item = FanCurveSel.Items[i] as ComboBoxItem;
        if (item == null) continue;
        var channel = (FanCurveChannel)i;
        string label = ChannelDisplayLabel(channel);
        if (_curveEditor.HasPreset(_currentPresetKey) && _curveEditor.IsDirty(_currentPresetKey, channel))
          label += " *";
        if (!Equals(item.Content as string, label)) item.Content = label;
      }
    }

    static bool IsTextInputObject(object source) {
      var d = source as DependencyObject;
      while (d != null) {
        if (d is TextBox || d is PasswordBox || d is ComboBox) return true;
        if (d is Visual) d = VisualTreeHelper.GetParent(d);
        else d = LogicalTreeHelper.GetParent(d);
      }
      return false;
    }

    void FanPage_PreviewKeyDown(object sender, KeyEventArgs e) {
      if (IsTextInputObject(e.OriginalSource)) return;
      if (_curveDragging && e.Key == Key.Escape) {
        FinishCurveDrag(true);
        e.Handled = true;
        return;
      }
      if (FanCurveCard == null || !FanCurveCard.IsKeyboardFocusWithin) return;
      if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) {
        if (e.Key == Key.Z) {
          if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) RedoCurve();
          else UndoCurve();
          e.Handled = true;
        } else if (e.Key == Key.Y) {
          RedoCurve();
          e.Handled = true;
        }
        return;
      }
      if (!_curveDragging && CurvePointList.IsKeyboardFocusWithin && Keyboard.Modifiers == ModifierKeys.None && e.Key == Key.Delete) {
        RemoveSelectedCurvePoint();
        e.Handled = true;
      }
    }

    void CurveBodyGrid_SizeChanged(object sender, SizeChangedEventArgs e) {
      UpdateCurveResponsiveLayout(e.NewSize.Width);
    }

    void UpdateCurveResponsiveLayout(double width) {
      if (CurveSidePanel == null || CurveBodyGrid == null
          || CurveBodyGrid.ColumnDefinitions.Count < 2 || CurveBodyGrid.RowDefinitions.Count < 2) return;
      var sideColumn = CurveBodyGrid.ColumnDefinitions[1];
      var sideRow = CurveBodyGrid.RowDefinitions[1];
      bool narrow = width > 0 && width < 820;
      if (_curveResponsiveInit && narrow == _curveNarrow) return;
      _curveResponsiveInit = true;
      _curveNarrow = narrow;
      if (narrow) {
        sideColumn.Width = new GridLength(0);
        sideRow.Height = GridLength.Auto;
        Grid.SetRow(CurveSidePanel, 1);
        Grid.SetColumn(CurveSidePanel, 0);
        CurveSidePanel.Margin = new Thickness(0, 10, 0, 0);
        CurveSidePanel.Padding = new Thickness(0, 10, 0, 0);
        CurveSidePanel.BorderThickness = new Thickness(0, 1, 0, 0);
      } else {
        sideColumn.Width = new GridLength(300);
        sideRow.Height = new GridLength(0);
        Grid.SetRow(CurveSidePanel, 0);
        Grid.SetColumn(CurveSidePanel, 1);
        CurveSidePanel.Margin = new Thickness(12, 0, 0, 0);
        CurveSidePanel.Padding = new Thickness(12, 0, 0, 0);
        CurveSidePanel.BorderThickness = new Thickness(1, 0, 0, 0);
      }
    }

    string CurveErrorMessage(FanCurveEditError error) {
      switch (error) {
        case FanCurveEditError.TempRange: return Strings.FanCurveErrTempRange;
        case FanCurveEditError.TempOrder: return Strings.FanCurveErrTempOrder;
        case FanCurveEditError.RpmRange: return Strings.FanCurveErrRpmRange;
        case FanCurveEditError.MinPoints: return Strings.FanCurveErrMinPoints;
        case FanCurveEditError.MaxPoints: return Strings.FanCurveErrMaxPoints;
        case FanCurveEditError.NoFreeTemp: return Strings.FanCurveErrNoFreeTemp;
        default: return Strings.FanCurveErrInvalid;
      }
    }

    void SetCurveFeedback(string text, bool error) {
      if (CurveFeedbackText == null) return;
      CurveFeedbackText.Text = text ?? "";
      CurveFeedbackText.SetResourceReference(TextBlock.ForegroundProperty, error ? "AccentRedBrush" : "TextSecondaryBrush");
    }

    void RenderCurveLegend() {
      if (CurveLegendPanel == null) return;
      CurveLegendPanel.Children.Clear();
      _sameCurveNote = null;
      if (!_curveEditor.IsReady || _curveEditor.ActivePresetKey != _currentPresetKey) return;
      var active = _curveEditor.ActiveChannel;
      var line = new Line { X1 = 0, Y1 = 5, X2 = 20, Y2 = 5, Width = 20, Height = 10, StrokeThickness = 2, VerticalAlignment = VerticalAlignment.Center };
      line.SetResourceReference(Shape.StrokeProperty, "AccentOmenBrush");
      AddCurveLegendItem(line, ChannelDisplayLabel(active));
      if (CurveOverlayCheck != null && CurveOverlayCheck.IsChecked == true) {
        var other = CompareChannel(active);
        var dashed = new Line { X1 = 0, Y1 = 5, X2 = 20, Y2 = 5, Width = 20, Height = 10, StrokeThickness = 2, StrokeDashArray = new DoubleCollection { 4, 3 }, VerticalAlignment = VerticalAlignment.Center };
        dashed.SetResourceReference(Shape.StrokeProperty, "TextSecondaryBrush");
        AddCurveLegendItem(dashed, ChannelDisplayLabel(other) + " " + Strings.FanCurveCompareLegend);
        _sameCurveNote = new TextBlock { Text = Strings.CurveSame, VerticalAlignment = VerticalAlignment.Center };
        _sameCurveNote.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        _sameCurveNote.SetResourceReference(TextBlock.FontSizeProperty, "FontSizeCaption");
        CurveLegendPanel.Children.Add(_sameCurveNote);
        UpdateComparison();
      }
      if (_curveSimulation == null || _curveSimulation.HasWorkingPoint) {
        var dot = new Ellipse { Width = 10, Height = 10, StrokeThickness = 2, Fill = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Center };
        dot.SetResourceReference(Shape.StrokeProperty, "AccentBlueBrush");
        AddCurveLegendItem(dot, Strings.FanCurveWorkingPoint);
      }
    }

    void UpdateComparison() {
      if (_sameCurveNote == null) return;
      var other = _curveEditor.GetDraft(_currentPresetKey, CompareChannel(_curveEditor.ActiveChannel));
      // 保留布局空间，避免拖动时换行引起画布跳动。
      _sameCurveNote.Visibility = FanCurveRules.CurveEquals(_curveEditor.Draft, other) ? Visibility.Visible : Visibility.Hidden;
    }

    void AddCurveLegendItem(UIElement swatch, string text) {
      var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 14, 2), VerticalAlignment = VerticalAlignment.Center };
      panel.Children.Add(swatch);
      var label = new TextBlock { Text = text, Margin = new Thickness(5, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
      label.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
      label.SetResourceReference(TextBlock.FontSizeProperty, "FontSizeCaption");
      panel.Children.Add(label);
      CurveLegendPanel.Children.Add(panel);
    }

    void RenderCurveEditor(bool rebuildList) {
      if (FanCurveCanvas == null) return;
      UpdateCurveResponsiveLayout(CurveBodyGrid != null ? CurveBodyGrid.ActualWidth : 0);
      UpdateChannelComboText();
      RenderCurveCanvas();
      UpdateCurveSidePanel(rebuildList);
      RefreshCurveSimulation();
      RenderCurveLegend();
    }

    void AddCanvasChild(UIElement child) {
      child.IsHitTestVisible = false;
      FanCurveCanvas.Children.Add(child);
    }

    bool GetPlotRect(out double L, out double R, out double T, out double B) {
      double w = FanCurveCanvas == null ? 0 : FanCurveCanvas.ActualWidth;
      double h = FanCurveCanvas == null ? 0 : FanCurveCanvas.ActualHeight;
      L = CurvePadL;
      R = w - CurvePadR;
      T = CurvePadT;
      B = h - CurvePadB;
      return w >= 180 && h >= 140 && (R - L) >= 80 && (B - T) >= 80;
    }

    static double TempToX(double temp, double L, double R) {
      return L + (temp - FanCurveRules.MinTemp) / (double)(FanCurveRules.MaxTemp - FanCurveRules.MinTemp) * (R - L);
    }

    static double RpmToY(double rpm, double T, double B) {
      return B - (rpm / (double)FanCurveRules.MaxRpm) * (B - T);
    }

    static double XToTemp(double x, double L, double R) {
      return FanCurveRules.MinTemp + (x - L) / (R - L) * (FanCurveRules.MaxTemp - FanCurveRules.MinTemp);
    }

    static double YToRpm(double y, double T, double B) {
      return (B - y) / (B - T) * FanCurveRules.MaxRpm;
    }

    static int RoundCurveTemp(double temp) {
      return FanCurveRules.Clamp((int)Math.Round(temp), FanCurveRules.MinTemp, FanCurveRules.MaxTemp);
    }

    static int RoundCurveRpm(double rpm) {
      int rounded = (int)Math.Round(rpm / 100.0) * 100;
      return FanCurveRules.Clamp(rounded, FanCurveRules.MinRpm, FanCurveRules.MaxRpm);
    }

    void RenderCurveCanvas() {
      if (FanCurveCanvas == null) return;
      FanCurveCanvas.Children.Clear();
      _curveVisuals = new CurveVisuals();
      double L, R, T, B;
      if (!GetPlotRect(out L, out R, out T, out B)) return;
      if (!_curveEditor.IsReady || _curveEditor.ActivePresetKey != _currentPresetKey) return;
      var draft = _curveEditor.Draft;
      if (draft == null || draft.Count == 0) return;
      _curveVisuals.HasPlot = true;
      _curveVisuals.L = L;
      _curveVisuals.R = R;
      _curveVisuals.T = T;
      _curveVisuals.B = B;

      for (int temp = 20; temp <= 100; temp += 10) {
        double x = TempToX(temp, L, R);
        var vline = new Line { X1 = x, Y1 = T, X2 = x, Y2 = B, StrokeThickness = 0.8, StrokeDashArray = new DoubleCollection { 3, 4 }, Opacity = 0.45 };
        vline.SetResourceReference(Shape.StrokeProperty, "BorderDefaultBrush");
        AddCanvasChild(vline);
        var tlabel = new TextBlock { Text = temp.ToString(CultureInfo.InvariantCulture) + "°C", FontSize = 10 };
        tlabel.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        Canvas.SetLeft(tlabel, x - 11);
        Canvas.SetTop(tlabel, B + 5);
        AddCanvasChild(tlabel);
      }
      for (int rpm = 0; rpm <= FanCurveRules.MaxRpm; rpm += 1600) {
        double y = RpmToY(rpm, T, B);
        var hline = new Line { X1 = L, Y1 = y, X2 = R, Y2 = y, StrokeThickness = 0.8, StrokeDashArray = new DoubleCollection { 3, 4 }, Opacity = 0.45 };
        hline.SetResourceReference(Shape.StrokeProperty, "BorderDefaultBrush");
        AddCanvasChild(hline);
        var rlabel = new TextBlock { Text = rpm.ToString(CultureInfo.InvariantCulture), FontSize = 10 };
        rlabel.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        Canvas.SetLeft(rlabel, 2);
        Canvas.SetTop(rlabel, y - 8);
        AddCanvasChild(rlabel);
      }
      var axisTitle = new TextBlock { Text = "RPM", FontSize = 10 };
      axisTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
      Canvas.SetLeft(axisTitle, 2);
      Canvas.SetTop(axisTitle, 2);
      AddCanvasChild(axisTitle);

      if (CurveOverlayCheck != null && CurveOverlayCheck.IsChecked == true) {
        var other = CompareChannel(_curveEditor.ActiveChannel);
        var otherPoints = _curveEditor.GetDraft(_currentPresetKey, other);
        if (otherPoints != null && otherPoints.Count >= 2) {
          var compare = new Polyline { StrokeThickness = 1.6, StrokeDashArray = new DoubleCollection { 5, 4 }, Opacity = 0.85, StrokeLineJoin = PenLineJoin.Round };
          compare.SetResourceReference(Shape.StrokeProperty, "TextSecondaryBrush");
          foreach (var p in otherPoints)
            compare.Points.Add(new Point(TempToX(p.temp, L, R), RpmToY(p.rpm, T, B)));
          AddCanvasChild(compare);
          _curveVisuals.CompareLine = compare;
        }
      }

      var guideV = new Line { StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 3, 4 }, Opacity = 0.4 };
      guideV.SetResourceReference(Shape.StrokeProperty, "AccentOmenBrush");
      AddCanvasChild(guideV);
      _curveVisuals.GuideV = guideV;
      var guideH = new Line { StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 3, 4 }, Opacity = 0.4 };
      guideH.SetResourceReference(Shape.StrokeProperty, "AccentOmenBrush");
      AddCanvasChild(guideH);
      _curveVisuals.GuideH = guideH;

      var main = new Polyline { StrokeThickness = 2.5, StrokeLineJoin = PenLineJoin.Round };
      main.SetResourceReference(Shape.StrokeProperty, "AccentOmenBrush");
      foreach (var p in draft)
        main.Points.Add(new Point(TempToX(p.temp, L, R), RpmToY(p.rpm, T, B)));
      AddCanvasChild(main);
      _curveVisuals.MainLine = main;

      int selected = _curveEditor.SelectedIndex;
      for (int i = 0; i < draft.Count; i++) {
        double px = TempToX(draft[i].temp, L, R);
        double py = RpmToY(draft[i].rpm, T, B);
        var hoverRing = new Ellipse { Width = 18, Height = 18, StrokeThickness = 1, Fill = Brushes.Transparent, Visibility = Visibility.Collapsed };
        hoverRing.SetResourceReference(Shape.StrokeProperty, "AccentOmenBrush");
        Canvas.SetLeft(hoverRing, px - 9);
        Canvas.SetTop(hoverRing, py - 9);
        AddCanvasChild(hoverRing);
        _curveVisuals.HoverRings.Add(hoverRing);

        var point = new Ellipse { Width = 10, Height = 10, StrokeThickness = 2 };
        point.SetResourceReference(Shape.StrokeProperty, "AccentOmenBrush");
        point.SetResourceReference(Shape.FillProperty, i == selected ? "AccentOmenBrush" : "BgPrimaryBrush");
        Canvas.SetLeft(point, px - 5);
        Canvas.SetTop(point, py - 5);
        AddCanvasChild(point);
        _curveVisuals.Points.Add(point);
      }

      var selectedRing = new Ellipse { Width = 22, Height = 22, StrokeThickness = 1.5, Fill = Brushes.Transparent };
      selectedRing.SetResourceReference(Shape.StrokeProperty, "AccentOmenBrush");
      AddCanvasChild(selectedRing);
      _curveVisuals.SelectedRing = selectedRing;

      var workingV = new Line { StrokeThickness = 1.2, StrokeDashArray = new DoubleCollection { 3, 3 }, Opacity = 0.65 };
      workingV.SetResourceReference(Shape.StrokeProperty, "AccentBlueBrush");
      AddCanvasChild(workingV);
      _curveVisuals.WorkingV = workingV;
      var workingH = new Line { StrokeThickness = 1.2, StrokeDashArray = new DoubleCollection { 3, 3 }, Opacity = 0.65 };
      workingH.SetResourceReference(Shape.StrokeProperty, "AccentBlueBrush");
      AddCanvasChild(workingH);
      _curveVisuals.WorkingH = workingH;
      var workingOuter = new Ellipse { Width = 16, Height = 16, StrokeThickness = 2, Fill = Brushes.Transparent };
      workingOuter.SetResourceReference(Shape.StrokeProperty, "AccentBlueBrush");
      AddCanvasChild(workingOuter);
      _curveVisuals.WorkingOuter = workingOuter;
      var workingInner = new Ellipse { Width = 8, Height = 8 };
      workingInner.SetResourceReference(Shape.FillProperty, "AccentBlueBrush");
      AddCanvasChild(workingInner);
      _curveVisuals.WorkingInner = workingInner;

      var calloutText = new TextBlock { FontSize = 12, FontWeight = FontWeights.SemiBold };
      calloutText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
      var callout = new Border {
        BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
        Padding = new Thickness(6, 3, 6, 3), Child = calloutText
      };
      callout.SetResourceReference(Border.BackgroundProperty, "BgElevatedBrush");
      callout.SetResourceReference(Border.BorderBrushProperty, "AccentOmenBrush");
      AddCanvasChild(callout);
      _curveVisuals.CalloutBorder = callout;
      _curveVisuals.CalloutText = calloutText;

      PositionSelectedCurveElements();
      UpdateCurveHoverVisuals();
      ApplyWorkingPointVisuals(_curveSimulation);
    }

    void PositionSelectedCurveElements() {
      var v = _curveVisuals;
      if (v == null || !v.HasPlot || !_curveEditor.IsReady) return;
      var draft = _curveEditor.Draft;
      if (draft == null || draft.Count == 0) return;
      int idx = _curveEditor.SelectedIndex;
      if (idx < 0 || idx >= draft.Count) return;
      double px = TempToX(draft[idx].temp, v.L, v.R);
      double py = RpmToY(draft[idx].rpm, v.T, v.B);
      if (v.SelectedRing != null) {
        Canvas.SetLeft(v.SelectedRing, px - 11);
        Canvas.SetTop(v.SelectedRing, py - 11);
      }
      if (v.GuideV != null) { v.GuideV.X1 = px; v.GuideV.Y1 = py; v.GuideV.X2 = px; v.GuideV.Y2 = v.B; }
      if (v.GuideH != null) { v.GuideH.X1 = v.L; v.GuideH.Y1 = py; v.GuideH.X2 = px; v.GuideH.Y2 = py; }
      if (v.CalloutBorder != null && v.CalloutText != null) {
        v.CalloutText.Text = ((int)draft[idx].temp).ToString(CultureInfo.InvariantCulture) + "°C  ·  "
            + draft[idx].rpm.ToString(CultureInfo.InvariantCulture) + " RPM";
        v.CalloutBorder.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double cw = v.CalloutBorder.DesiredSize.Width;
        double ch = v.CalloutBorder.DesiredSize.Height;
        double canvasW = FanCurveCanvas.ActualWidth;
        double left = px - cw / 2.0;
        if (left < 4) left = 4;
        if (left + cw > canvasW - 4) left = Math.Max(4, canvasW - 4 - cw);
        double top = py - ch - 14;
        if (top < v.T - 8) top = py + 14;
        if (top + ch > FanCurveCanvas.ActualHeight - 4)
          top = Math.Max(4, FanCurveCanvas.ActualHeight - 4 - ch);
        Canvas.SetLeft(v.CalloutBorder, left);
        Canvas.SetTop(v.CalloutBorder, top);
      }
    }

    void UpdateCurveHoverVisuals() {
      var v = _curveVisuals;
      if (v == null) return;
      for (int i = 0; i < v.HoverRings.Count; i++) {
        bool show = !_curveDragging && _curveHover == i;
        v.HoverRings[i].Visibility = show ? Visibility.Visible : Visibility.Collapsed;
      }
    }

    void ApplyWorkingPointVisuals(FanCurveSimulationState sim) {
      var v = _curveVisuals;
      if (v == null || !v.HasPlot) return;
      bool show = sim != null && sim.HasWorkingPoint && sim.WorkingChannel == _curveEditor.ActiveChannel;
      if (v.WorkingV != null) v.WorkingV.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
      if (v.WorkingH != null) v.WorkingH.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
      if (v.WorkingOuter != null) v.WorkingOuter.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
      if (v.WorkingInner != null) v.WorkingInner.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
      if (!show) return;
      double px = TempToX(sim.WorkingTemp, v.L, v.R);
      double py = RpmToY(sim.WorkingRpm, v.T, v.B);
      if (v.WorkingV != null) { v.WorkingV.X1 = px; v.WorkingV.Y1 = py; v.WorkingV.X2 = px; v.WorkingV.Y2 = v.B; }
      if (v.WorkingH != null) { v.WorkingH.X1 = v.L; v.WorkingH.Y1 = py; v.WorkingH.X2 = px; v.WorkingH.Y2 = py; }
      if (v.WorkingOuter != null) {
        Canvas.SetLeft(v.WorkingOuter, px - 8);
        Canvas.SetTop(v.WorkingOuter, py - 8);
      }
      if (v.WorkingInner != null) {
        Canvas.SetLeft(v.WorkingInner, px - 4);
        Canvas.SetTop(v.WorkingInner, py - 4);
      }
    }

    void UpdateCurveDragVisuals() {
      var v = _curveVisuals;
      if (v == null || !v.HasPlot || !_curveEditor.IsReady) return;
      var draft = _curveEditor.Draft;
      if (draft == null || draft.Count == 0) return;
      int idx = _curveEditor.SelectedIndex;
      if (idx < 0 || idx >= draft.Count) return;
      double px = TempToX(draft[idx].temp, v.L, v.R);
      double py = RpmToY(draft[idx].rpm, v.T, v.B);
      if (v.MainLine != null && idx < v.MainLine.Points.Count)
        v.MainLine.Points[idx] = new Point(px, py);
      if (idx < v.Points.Count) {
        Canvas.SetLeft(v.Points[idx], px - 5);
        Canvas.SetTop(v.Points[idx], py - 5);
      }
      if (idx < v.HoverRings.Count) {
        Canvas.SetLeft(v.HoverRings[idx], px - 9);
        Canvas.SetTop(v.HoverRings[idx], py - 9);
      }
      PositionSelectedCurveElements();
    }

    void UpdateCurveSidePanel(bool rebuildList) {
      bool ready = _curveEditor.IsReady && _curveEditor.ActivePresetKey == _currentPresetKey;
      if (!ready) {
        if (CurveStatusText != null) CurveStatusText.Text = "";
        if (CurveUndoBtn != null) CurveUndoBtn.IsEnabled = false;
        if (CurveRedoBtn != null) CurveRedoBtn.IsEnabled = false;
        if (CurveDiscardBtn != null) CurveDiscardBtn.IsEnabled = false;
        if (FanCurveApplyBtn != null) FanCurveApplyBtn.IsEnabled = false;
        if (CurvePointList != null) CurvePointList.IsEnabled = false;
        return;
      }
      var draft = _curveEditor.Draft;
      int count = draft == null ? 0 : draft.Count;
      int idx = _curveEditor.SelectedIndex;
      bool dirty = _curveEditor.IsCurrentPresetDirty;
      bool following = Fan3CurveSupported() && !_curveEditor.ThirdSaved;
      CurveFollowNote.Visibility = following && _curveEditor.ActiveChannel == FanCurveChannel.Fan3 ? Visibility.Visible : Visibility.Collapsed;
      EnableThirdCurve.Visibility = CurveFollowNote.Visibility;
      EnableThirdCurve.IsEnabled = !_curveDragging && !dirty;
      UpdateComparison();
      CurveStatusText.Text = dirty ? Strings.FanCurveDirty : CurveFollowNote.Visibility == Visibility.Visible ? Strings.CurveFollowing : Strings.FanCurveClean;
      CurveStatusText.SetResourceReference(TextBlock.ForegroundProperty, dirty ? "AccentYellowBrush" : "TextSecondaryBrush");
      CurveUndoBtn.IsEnabled = _curveEditor.CanUndo && !_curveDragging;
      CurveRedoBtn.IsEnabled = _curveEditor.CanRedo && !_curveDragging;
      CurveDiscardBtn.IsEnabled = dirty && !_curveDragging;
      FanCurveApplyBtn.IsEnabled = !_curveDragging;
      CurveCountText.Text = Strings.FanCurvePointCount(count.ToString(CultureInfo.InvariantCulture));
      CurveCounterText.Text = count == 0 ? "0 / 0"
          : (idx + 1).ToString(CultureInfo.InvariantCulture) + " / " + count.ToString(CultureInfo.InvariantCulture);
      CurvePrevBtn.IsEnabled = idx > 0 && !_curveDragging;
      CurveNextBtn.IsEnabled = idx < count - 1 && !_curveDragging;
      UpdateCurveInputTexts();
      if (count > 0) {
        var point = draft[idx];
        int lo = idx > 0 ? (int)draft[idx - 1].temp + 1 : FanCurveRules.MinTemp;
        int hi = idx < count - 1 ? (int)draft[idx + 1].temp - 1 : FanCurveRules.MaxTemp;
        CurveTempDecBtn.IsEnabled = (int)point.temp > lo && !_curveDragging;
        CurveTempIncBtn.IsEnabled = (int)point.temp < hi && !_curveDragging;
        CurveRpmDecBtn.IsEnabled = point.rpm > FanCurveRules.MinRpm && !_curveDragging;
        CurveRpmIncBtn.IsEnabled = point.rpm < FanCurveRules.MaxRpm && !_curveDragging;
      } else {
        CurveTempDecBtn.IsEnabled = false;
        CurveTempIncBtn.IsEnabled = false;
        CurveRpmDecBtn.IsEnabled = false;
        CurveRpmIncBtn.IsEnabled = false;
      }
      CurveDelBtn.IsEnabled = count > FanCurveRules.MinPoints && !_curveDragging;
      CurveAddBtn.IsEnabled = count < FanCurveRules.MaxPoints && !_curveDragging;
      CurvePointList.IsEnabled = count > 0;
      if (rebuildList) RebuildCurveList();
      else UpdateCurveListSelectedRow();
    }

    void RebuildCurveList() {
      if (CurvePointList == null) return;
      _updatingCurveList = true;
      try {
        CurvePointList.Items.Clear();
        _curveRows.Clear();
        if (_curveEditor.IsReady) {
          var draft = _curveEditor.Draft;
          if (draft != null) {
            for (int i = 0; i < draft.Count; i++) {
              var item = new ListBoxItem { Tag = i };
              var grid = new Grid();
              grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(38) });
              grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
              grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
              var indexCell = MakeCurveListCell((i + 1).ToString("00", CultureInfo.InvariantCulture), TextAlignment.Left, "FontSizeCaption", "TextSecondaryBrush");
              var tempCell = MakeCurveListCell(((int)draft[i].temp).ToString(CultureInfo.InvariantCulture), TextAlignment.Right, "FontSizeBody", "TextPrimaryBrush");
              var rpmCell = MakeCurveListCell(draft[i].rpm.ToString(CultureInfo.InvariantCulture), TextAlignment.Right, "FontSizeBody", "TextPrimaryBrush");
              Grid.SetColumn(indexCell, 0);
              Grid.SetColumn(tempCell, 1);
              Grid.SetColumn(rpmCell, 2);
              grid.Children.Add(indexCell);
              grid.Children.Add(tempCell);
              grid.Children.Add(rpmCell);
              item.Content = grid;
              CurvePointList.Items.Add(item);
              _curveRows.Add(new CurveRowRefs { Item = item, Temp = tempCell, Rpm = rpmCell });
            }
          }
        }
        int selected = _curveEditor.IsReady ? _curveEditor.SelectedIndex : -1;
        if (selected >= 0 && selected < CurvePointList.Items.Count) {
          CurvePointList.SelectedIndex = selected;
          CurvePointList.ScrollIntoView(CurvePointList.Items[selected]);
        }
      } finally {
        _updatingCurveList = false;
      }
    }

    static TextBlock MakeCurveListCell(string text, TextAlignment alignment, string fontSizeKey, string brushKey) {
      var cell = new TextBlock { Text = text, TextAlignment = alignment, VerticalAlignment = VerticalAlignment.Center };
      cell.SetResourceReference(TextBlock.FontSizeProperty, fontSizeKey);
      cell.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
      return cell;
    }

    void UpdateCurveListSelectedRow() {
      if (CurvePointList == null || !_curveEditor.IsReady) return;
      var draft = _curveEditor.Draft;
      if (draft == null || _curveRows.Count != draft.Count) { RebuildCurveList(); return; }
      _updatingCurveList = true;
      try {
        int selected = _curveEditor.SelectedIndex;
        if (CurvePointList.SelectedIndex != selected) CurvePointList.SelectedIndex = selected;
        if (selected >= 0 && selected < _curveRows.Count) {
          _curveRows[selected].Temp.Text = ((int)draft[selected].temp).ToString(CultureInfo.InvariantCulture);
          _curveRows[selected].Rpm.Text = draft[selected].rpm.ToString(CultureInfo.InvariantCulture);
        }
      } finally {
        _updatingCurveList = false;
      }
    }

    void CurvePointList_SelectionChanged(object sender, SelectionChangedEventArgs e) {
      if (_updatingCurveList || !IsLoaded || _curveDragging) return;
      int index = CurvePointList.SelectedIndex;
      if (index < 0) return;
      SelectCurvePoint(index, true);
    }

    void SelectCurvePoint(int index, bool focusCanvas) {
      if (!_curveEditor.IsReady) return;
      _curveEditor.Select(index);
      _curveHover = -1;
      SetCurveFeedback("", false);
      RenderCurveCanvas();
      UpdateCurveSidePanel(false);
      RefreshCurveSimulation();
      if (focusCanvas) FanCurveCanvas.Focus();
    }

    void CurvePrev_Click(object sender, RoutedEventArgs e) {
      SelectCurvePoint(_curveEditor.SelectedIndex - 1, true);
    }

    void CurveNext_Click(object sender, RoutedEventArgs e) {
      SelectCurvePoint(_curveEditor.SelectedIndex + 1, true);
    }

    void UpdateCurveInputTexts() {
      if (CurveTempBox == null || CurveRpmBox == null) return;
      if (!_curveEditor.IsReady) {
        CurveTempBox.Text = "";
        CurveRpmBox.Text = "";
        return;
      }
      var draft = _curveEditor.Draft;
      int idx = _curveEditor.SelectedIndex;
      if (draft == null || draft.Count == 0 || idx < 0 || idx >= draft.Count) {
        CurveTempBox.Text = "";
        CurveRpmBox.Text = "";
        return;
      }
      string tempText = ((int)draft[idx].temp).ToString(CultureInfo.InvariantCulture);
      string rpmText = draft[idx].rpm.ToString(CultureInfo.InvariantCulture);
      if (!string.Equals(CurveTempBox.Text, tempText, StringComparison.Ordinal)) CurveTempBox.Text = tempText;
      if (!string.Equals(CurveRpmBox.Text, rpmText, StringComparison.Ordinal)) CurveRpmBox.Text = rpmText;
    }

    bool CommitCurveInputs() {
      if (!_curveEditor.IsReady || CurveTempBox == null || CurveRpmBox == null) return false;
      int temp, rpm;
      if (!int.TryParse(CurveTempBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out temp) ||
          !int.TryParse(CurveRpmBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out rpm)) {
        SetCurveFeedback(Strings.FanCurveErrInvalid, true);
        return false;
      }
      var outcome = _curveEditor.SetSelectedExact(temp, rpm);
      if (!outcome.Ok) {
        SetCurveFeedback(CurveErrorMessage(outcome.Error), true);
        return false;
      }
      if (outcome.Changed) {
        SetCurveFeedback("", false);
        AfterCurveNonStructuralChange();
      } else {
        UpdateCurveInputTexts();
      }
      return true;
    }

    void CurveInput_LostFocus(object sender, RoutedEventArgs e) {
      if (!IsLoaded || _curveDragging) return;
      CommitCurveInputs();
    }

    void CurveInput_KeyDown(object sender, KeyEventArgs e) {
      if (e.Key == Key.Enter) {
        e.Handled = true;
        if (CommitCurveInputs()) FanCurveCanvas.Focus();
      } else if (e.Key == Key.Escape) {
        e.Handled = true;
        UpdateCurveInputTexts();
        SetCurveFeedback("", false);
        FanCurveCanvas.Focus();
      }
    }

    void CurveTempDec_Click(object sender, RoutedEventArgs e) { StepSelectedCurve(-1, 0); }
    void CurveTempInc_Click(object sender, RoutedEventArgs e) { StepSelectedCurve(1, 0); }
    void CurveRpmDec_Click(object sender, RoutedEventArgs e) { StepSelectedCurve(0, -100); }
    void CurveRpmInc_Click(object sender, RoutedEventArgs e) { StepSelectedCurve(0, 100); }
    void NudgeCurve(int tempDelta, int rpmDelta) { StepSelectedCurve(tempDelta, rpmDelta); }

    void StepSelectedCurve(int tempDelta, int rpmDelta) {
      if (!_curveEditor.IsReady || _curveDragging) return;
      var outcome = _curveEditor.StepSelected(tempDelta, rpmDelta);
      if (!outcome.Ok) {
        SetCurveFeedback(CurveErrorMessage(outcome.Error), true);
        return;
      }
      if (outcome.Adjusted) SetCurveFeedback(Strings.FanCurveAdjusted, false);
      else if (outcome.Changed) SetCurveFeedback("", false);
      if (outcome.Changed) AfterCurveNonStructuralChange();
      else UpdateCurveInputTexts();
    }

    void AfterCurveNonStructuralChange() {
      UpdateChannelComboText();
      UpdateCurveDragVisuals();
      UpdateCurveSidePanel(false);
      RefreshCurveSimulation();
    }

    void AddCurvePointAt(int? temp, int? rpm) {
      if (!_curveEditor.IsReady || _curveDragging) return;
      var outcome = _curveEditor.AddPoint(temp, rpm);
      if (!outcome.Ok) {
        SetCurveFeedback(CurveErrorMessage(outcome.Error), true);
        return;
      }
      SetCurveFeedback("", false);
      RenderCurveEditor(true);
      FanCurveCanvas.Focus();
    }

    void CurveAdd_Click(object sender, RoutedEventArgs e) {
      AddCurvePointAt(null, null);
    }

    void CurveDel_Click(object sender, RoutedEventArgs e) {
      RemoveSelectedCurvePoint();
    }

    void RemoveSelectedCurvePoint() {
      if (!_curveEditor.IsReady || _curveDragging) return;
      var outcome = _curveEditor.RemoveSelected();
      if (!outcome.Ok) {
        SetCurveFeedback(CurveErrorMessage(outcome.Error), true);
        return;
      }
      SetCurveFeedback("", false);
      RenderCurveEditor(true);
      FanCurveCanvas.Focus();
    }

    void UndoCurve() {
      if (!_curveEditor.IsReady || _curveDragging) return;
      if (!_curveEditor.Undo()) return;
      SetCurveFeedback("", false);
      RenderCurveEditor(true);
    }

    void RedoCurve() {
      if (!_curveEditor.IsReady || _curveDragging) return;
      if (!_curveEditor.Redo()) return;
      SetCurveFeedback("", false);
      RenderCurveEditor(true);
    }

    void CurveUndo_Click(object sender, RoutedEventArgs e) {
      UndoCurve();
      FanCurveCanvas.Focus();
    }

    void CurveRedo_Click(object sender, RoutedEventArgs e) {
      RedoCurve();
      FanCurveCanvas.Focus();
    }

    void CurveDiscard_Click(object sender, RoutedEventArgs e) {
      if (!_curveEditor.IsReady || _curveDragging) return;
      if (!_curveEditor.DiscardPreset()) {
        SetCurveFeedback(Strings.FanCurveDiscardNone, false);
        return;
      }
      SetCurveFeedback(Strings.FanCurveDiscardDone, false);
      RenderCurveEditor(true);
    }

    void CurveOverlay_Changed(object sender, RoutedEventArgs e) {
      if (!IsLoaded || FanCurveCanvas == null || _curveEditor == null) return;
      if (!_curveEditor.IsReady || _curveEditor.ActivePresetKey != _currentPresetKey) return;
      RenderCurveCanvas();
      RefreshCurveSimulation();
      RenderCurveLegend();
    }

    int HitTestCurvePoint(Point pos) {
      if (!_curveEditor.IsReady) return -1;
      var draft = _curveEditor.Draft;
      double L, R, T, B;
      if (draft == null || !GetPlotRect(out L, out R, out T, out B)) return -1;
      int best = -1;
      double bestDist = 13;
      for (int i = 0; i < draft.Count; i++) {
        double px = TempToX(draft[i].temp, L, R);
        double py = RpmToY(draft[i].rpm, T, B);
        double dx = pos.X - px;
        double dy = pos.Y - py;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist < bestDist) {
          bestDist = dist;
          best = i;
        }
      }
      return best;
    }

    void FanCurveCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
      if (!_curveEditor.IsReady || _curveDragging) return;
      var pos = e.GetPosition(FanCurveCanvas);
      double L, R, T, B;
      if (!GetPlotRect(out L, out R, out T, out B)) return;
      int hit = HitTestCurvePoint(pos);
      if (e.ClickCount >= 2) {
        if (hit >= 0) return;
        if (pos.X >= L && pos.X <= R && pos.Y >= T && pos.Y <= B) {
          AddCurvePointAt(RoundCurveTemp(XToTemp(pos.X, L, R)), RoundCurveRpm(YToRpm(pos.Y, T, B)));
          e.Handled = true;
        }
        return;
      }
      if (hit < 0) {
        UpdateCurveInputTexts();
        SetCurveFeedback("", false);
        FanCurveCanvas.Focus();
        return;
      }
      _curveHover = -1;
      _curveEditor.Select(hit);
      _dragStart = pos;
      _dragMoved = false;
      _dragTemp = _curveEditor.Draft[hit].temp;
      _dragRpm = _curveEditor.Draft[hit].rpm;
      _curveEditor.BeginDrag();
      _curveDragging = true;
      RenderCurveCanvas();
      UpdateCurveSidePanel(false);
      RefreshCurveSimulation();
      FanCurveCanvas.Focus();
      if (!FanCurveCanvas.CaptureMouse()) { FinishCurveDrag(true); return; }
      FanCurveCanvas.Cursor = Cursors.SizeAll;
      e.Handled = true;
    }

    void FanCurveCanvas_MouseMove(object sender, MouseEventArgs e) {
      if (FanCurveCanvas == null) return;
      var pos = e.GetPosition(FanCurveCanvas);
      if (_curveDragging) {
        if (e.LeftButton != MouseButtonState.Pressed) {
          FinishCurveDrag(false);
          return;
        }
        double L, R, T, B;
        if (!GetPlotRect(out L, out R, out T, out B)) return;
        var delta = pos - _dragStart;
        if (!_dragMoved && delta.LengthSquared < 16) return;
        _dragMoved = true;
        int temp = RoundCurveTemp(_dragTemp + delta.X * (FanCurveRules.MaxTemp - FanCurveRules.MinTemp) / (R - L));
        int rpm = RoundCurveRpm(_dragRpm - delta.Y * FanCurveRules.MaxRpm / (B - T));
        bool lockTemp = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        bool lockRpm = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        var outcome = _curveEditor.DragTo(temp, rpm, lockTemp, lockRpm);
        if (outcome.Changed) {
          SetCurveFeedback("", false);
          AfterCurveNonStructuralChange();
        }
        return;
      }
      if (!_curveEditor.IsReady) return;
      int hit = HitTestCurvePoint(pos);
      if (hit != _curveHover) {
        _curveHover = hit;
        UpdateCurveHoverVisuals();
      }
      FanCurveCanvas.Cursor = hit >= 0 ? Cursors.Hand : Cursors.Cross;
    }

    void FanCurveCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) {
      if (_curveDragging) FinishCurveDrag(false);
    }

    void FanCurveCanvas_LostMouseCapture(object sender, MouseEventArgs e) {
      if (_curveDragging) FinishCurveDrag(true);
    }

    void FanCurveCanvas_MouseLeave(object sender, MouseEventArgs e) {
      if (!_curveDragging && _curveHover != -1) {
        _curveHover = -1;
        UpdateCurveHoverVisuals();
        FanCurveCanvas.Cursor = Cursors.Cross;
      }
    }

    void FanCurveCanvas_MouseRightButtonDown(object sender, MouseButtonEventArgs e) {
      if (!_curveEditor.IsReady || _curveDragging) return;
      var pos = e.GetPosition(FanCurveCanvas);
      int hit = HitTestCurvePoint(pos);
      if (hit >= 0) {
        _curveEditor.Select(hit);
        RemoveSelectedCurvePoint();
        e.Handled = true;
        return;
      }
      double L, R, T, B;
      if (!GetPlotRect(out L, out R, out T, out B)) return;
      if (pos.X >= L && pos.X <= R && pos.Y >= T && pos.Y <= B) {
        AddCurvePointAt(RoundCurveTemp(XToTemp(pos.X, L, R)), RoundCurveRpm(YToRpm(pos.Y, T, B)));
        e.Handled = true;
      }
    }

    void FanCurveCanvas_PreviewKeyDown(object sender, KeyEventArgs e) {
      if (!_curveEditor.IsReady) return;
      if (_curveDragging) {
        if (e.Key == Key.Escape) {
          FinishCurveDrag(true);
          e.Handled = true;
        }
        return;
      }
      if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0) return;
      switch (e.Key) {
        case Key.Left:
          NudgeCurve(-1, 0);
          e.Handled = true;
          break;
        case Key.Right:
          NudgeCurve(1, 0);
          e.Handled = true;
          break;
        case Key.Up:
          NudgeCurve(0, 100);
          e.Handled = true;
          break;
        case Key.Down:
          NudgeCurve(0, -100);
          e.Handled = true;
          break;
        case Key.Delete:
        case Key.Back:
          RemoveSelectedCurvePoint();
          e.Handled = true;
          break;
      }
    }

    void FinishCurveDrag(bool cancel) {
      if (!_curveDragging) return;
      _curveDragging = false;
      if (FanCurveCanvas.IsMouseCaptured) FanCurveCanvas.ReleaseMouseCapture();
      if (cancel) { _curveEditor.CancelDrag(); UpdateChannelComboText(); }
      else _curveEditor.EndDrag();
      _curveHover = -1;
      FanCurveCanvas.Cursor = Cursors.Cross;
      RenderCurveCanvas();
      UpdateCurveSidePanel(false);
      RefreshCurveSimulation();
    }

    void CurveSimSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) {
      if (!IsLoaded || CurveSimCpuSlider == null || CurveSimGpuSlider == null) return;
      _simCpuTemp = (float)Math.Round(CurveSimCpuSlider.Value);
      _simGpuTemp = (float)Math.Round(CurveSimGpuSlider.Value);
      RefreshCurveSimulation();
    }

    void RefreshCurveSimulation() {
      if (CurveSimCpuTempText == null) return;
      bool ready = _curveEditor.IsReady && _curveEditor.ActivePresetKey == _currentPresetKey;
      bool sync = ConfigService.FanSync;
      FanCurveSimulationState sim;
      if (ready) {
        sim = _curveEditor.Simulate(_currentPresetKey, _curveEditor.ActiveChannel, _simCpuTemp, _simGpuTemp, sync);
      } else {
        sim = new FanCurveSimulationState {
          Sync = sync,
          WorkingChannel = _curveEditor.ActiveChannel,
          CpuTemp = _simCpuTemp,
          GpuTemp = _simGpuTemp,
          MaxTemp = Math.Max(_simCpuTemp, _simGpuTemp)
        };
      }
      _curveSimulation = sim;
      CurveSimCpuTempText.Text = ((int)Math.Round(_simCpuTemp)).ToString(CultureInfo.InvariantCulture) + "°C";
      CurveSimGpuTempText.Text = ((int)Math.Round(_simGpuTemp)).ToString(CultureInfo.InvariantCulture) + "°C";
      CurveSimCpuRpmText.Text = Strings.FanCurveTargetLabel + " " + sim.CpuRpm.ToString(CultureInfo.InvariantCulture) + " RPM";
      CurveSimGpuRpmText.Text = Strings.FanCurveTargetLabel + " " + sim.GpuRpm.ToString(CultureInfo.InvariantCulture) + " RPM";
      bool fan3 = Fan3CurveSupported();
      CurveSimFan3Row.Visibility = fan3 ? Visibility.Visible : Visibility.Collapsed;
      CurveSimFan3Label.Text = Strings.FanCurveFan3Short;
      if (fan3) {
        if (!_curveEditor.ThirdSaved && !_curveEditor.IsDirty(FanCurveChannel.Fan3)
            && _curveEditor.ActiveChannel != FanCurveChannel.Fan3) {
          CurveSimFan3TempText.Text = "";
          CurveSimFan3RpmText.Text = Strings.CurveFollowing;
          CurveSimFan3Mode.Visibility = Visibility.Collapsed;
        } else {
          CurveSimFan3Mode.Visibility = Visibility.Visible;
          CurveSimFan3TempText.Text = ((int)Math.Round(sim.MaxTemp)).ToString(CultureInfo.InvariantCulture) + "°C";
          CurveSimFan3RpmText.Text = Strings.FanCurveTargetLabel + " " + sim.Fan3Rpm.ToString(CultureInfo.InvariantCulture) + " RPM";
        }
      }
      if (CurveSimSyncNote != null) {
        CurveSimSyncNote.Visibility = sync ? Visibility.Visible : Visibility.Collapsed;
        CurveSimSyncNote.Text = sync ? Strings.FanCurveSimSyncHint : "";
      }
      ApplyWorkingPointVisuals(sim);
    }

    void FanCurveSel_Changed(object s, SelectionChangedEventArgs e) {
      if (!IsLoaded || _loading) return;
      if (_curveDragging) FinishCurveDrag(true);
      var channel = ChannelFromCombo();
      if (_curveEditor.HasPreset(_currentPresetKey)) _curveEditor.ActivateChannel(channel);
      _curveHover = -1;
      SetCurveFeedback("", false);
      if (!_curveEditor.IsReady) EnsureEditorForCurrentPreset();
      if (!_curveEditor.IsReady) return;
      _curveEditor.ActivateChannel(channel);
      RenderCurveEditor(true);
    }

    void FanCurveApply_Click(object sender, RoutedEventArgs e) => ApplyEditor(false);
    void EnableThirdCurve_Click(object sender, RoutedEventArgs e) => ApplyEditor(true);

    bool CurrentSmartPreset(string key) => ConfigService.Preset == key &&
        (ConfigService.FanControl == "smart" || ConfigService.FanControl == "custom");

    void ApplyEditor(bool enableThird) {
      if (!_curveEditor.IsReady) return;
      if (_curveDragging) FinishCurveDrag(false);
      if (!CommitCurveInputs()) return;
      string presetKey = _currentPresetKey;
      if (!CurrentSmartPreset(presetKey) || !_curveEditor.HasPreset(presetKey) || _curveEditor.ActivePresetKey != presetKey) {
        SetCurveFeedback(Strings.FanCurveApplyPresetChanged, true);
        return;
      }
      if (enableThird && (!Fan3CurveSupported() || _curveEditor.IsCurrentPresetDirty)) return;
      var result = _curveEditor.Apply(presetKey, SaveCurveChannel, enableThird);
      if (!result.PresetChanged && result.Applied.Count > 0) {
        if (FanService.PublishEditorCurves(presetKey, _curveEditor, result))
          TrayService.fanControlTimer?.Change(0, 1000);
        else result.PresetChanged = true;
      }
      if (result.PresetChanged) {
        SetCurveFeedback(Strings.FanCurveApplyPresetChanged, true);
      } else if (result.Success) {
        SetCurveFeedback(result.Applied.Count == 0 ? Strings.FanCurveAppliedNone : Strings.FanCurveAppliedOk, false);
      } else {
        var parts = new List<string>();
        foreach (var kv in result.Errors)
          parts.Add(ChannelDisplayLabel(kv.Key) + ": " + kv.Value);
        SetCurveFeedback(Strings.FanCurveApplyFailed + string.Join("; ", parts), true);
      }
      RenderCurveEditor(true);
    }

    string SaveCurveChannel(string presetKey, FanCurveChannel channel, List<(float temp, int rpm)> points) {
      try {
        if (!CurrentSmartPreset(presetKey)) return Strings.FanCurveApplyPresetChanged;
        FanService.SavePresetCurve(presetKey, points, channel == FanCurveChannel.Gpu, fan3: channel == FanCurveChannel.Fan3);
        return null;
      } catch (Exception ex) {
        return ex.GetType().Name + ": " + ex.Message;
      }
    }

    // ── Import / Export / Share ──

    string CurveChannelLabel() {
      var channel = ChannelFromCombo();
      if (channel == FanCurveChannel.Fan3) return "Fan3";
      if (channel == FanCurveChannel.Gpu) return "GPU";
      return "CPU";
    }

    void FanExportBtn_Click(object sender, RoutedEventArgs e) {
      var points = _curveEditor.IsReady ? _curveEditor.CloneDraft() : null;
      if (points == null || points.Count < 2) {
        DialogHelper.Info(Strings.FanShareNoData, Strings.Hint);
        return;
      }
      var dlg = new Microsoft.Win32.SaveFileDialog {
        Title = Strings.FanCurveExportTitle,
        Filter = Strings.FanCurveFileFilter,
        DefaultExt = ".json",
        FileName = $"FanCurve_{CurveChannelLabel()}_{DateTime.Now:yyyyMMdd}.json"
      };
      if (dlg.ShowDialog() == true) {
        string name = CurveChannelLabel() + " Fan Curve";
        string json = FanService.ExportCurveToJson(points, name);
        if (!string.IsNullOrEmpty(json)) {
          try {
            File.WriteAllText(dlg.FileName, json, System.Text.Encoding.UTF8);
            DialogHelper.Info(Strings.FanCurveExportSuccess + "\n" + dlg.FileName, Strings.HelpWindowTitleBar);
          } catch (Exception ex) {
            DialogHelper.Error(Strings.FanCurveExportFailed + "\n" + ex.Message, Strings.HelpWindowTitleBar);
          }
        } else {
          DialogHelper.Error(Strings.FanCurveExportFailed, Strings.HelpWindowTitleBar);
        }
      }
    }

    void FanImportBtn_Click(object sender, RoutedEventArgs e) {
      string clip = null;
      try { clip = System.Windows.Clipboard.GetText(); } catch { }
      bool hasShareCode = !string.IsNullOrEmpty(clip) && clip.StartsWith("OXFC:", StringComparison.OrdinalIgnoreCase);

      if (hasShareCode) {
        int r = DialogHelper.YesNoCancel(
            Strings.FanShareCodeDetected(clip.Substring(0, Math.Min(clip.Length, 40)) + "..."),
            Strings.FanCurveImportTitle);
        if (r == 1) {
          ImportFromCode(clip);
          return;
        } else if (r == 0) {
          return;
        }
      }

      var dlg = new Microsoft.Win32.OpenFileDialog {
        Title = Strings.FanCurveImportTitle,
        Filter = Strings.FanCurveFileFilter,
        DefaultExt = ".json",
        Multiselect = false
      };
      if (dlg.ShowDialog() == true) {
        try {
          string json = File.ReadAllText(dlg.FileName, System.Text.Encoding.UTF8);
          ImportFromJson(json);
        } catch {
          DialogHelper.Error(Strings.FanCurveImportFailed, "OMEN X Hub");
        }
      }
    }

    void FanShareBtn_Click(object sender, RoutedEventArgs e) {
      var points = _curveEditor.IsReady ? _curveEditor.CloneDraft() : null;
      if (points == null || points.Count < 2) {
        DialogHelper.Info(Strings.FanShareNoDataToShare, Strings.Hint);
        return;
      }
      string name = CurveChannelLabel();
      string code = FanService.GenerateShareCode(points, name);
      if (string.IsNullOrEmpty(code)) {
        DialogHelper.Error(Strings.FanShareGenerateFail, Strings.HelpWindowTitleBar);
        return;
      }
      try {
        System.Windows.Clipboard.SetText(code);
        DialogHelper.Info(Strings.FanCurveShareCopied + "\n\n" + Strings.FanCurveShareGuide, "OMEN X Hub");
      } catch {
        var dlg = new System.Windows.Window {
          Title = Strings.FanShareWindowTitle,
          Width = 500, Height = 200,
          WindowStartupLocation = System.Windows.WindowStartupLocation.CenterOwner,
          Owner = System.Windows.Window.GetWindow(this),
          Content = new System.Windows.Controls.StackPanel { Margin = new System.Windows.Thickness(16) }
        };
        // ponytail: 关闭前断开 Owner,避免 owned window 关闭把主窗口误最小化(通用弹窗 bug)
        OmenSuperHub.Utils.WindowHelper.DetachOwnerOnClose(dlg);
        var stack = dlg.Content as System.Windows.Controls.StackPanel;
        stack.Children.Add(new System.Windows.Controls.TextBlock {
          Text = Strings.FanShareCopyInstruction, FontSize = 13, Margin = new System.Windows.Thickness(0, 0, 0, 8)
        });
        var box = new System.Windows.Controls.TextBox {
          Text = code, IsReadOnly = true, FontSize = 11,
          FontFamily = new System.Windows.Media.FontFamily("Consolas"),
          TextWrapping = System.Windows.TextWrapping.Wrap
        };
        stack.Children.Add(box);
        var btn = new System.Windows.Controls.Button {
          Content = Strings.FanShareClose, Width = 60, Height = 28, Margin = new System.Windows.Thickness(0, 8, 0, 0),
          HorizontalAlignment = System.Windows.HorizontalAlignment.Right
        };
        btn.Click += (s2, e2) => dlg.Close();
        stack.Children.Add(btn);
        dlg.ShowDialog();
      }
    }

    void ImportFromCode(string code) {
      var parsed = FanService.ParseShareCode(code);
      if (parsed == null) {
        DialogHelper.Error(Strings.FanShareInvalidCode, Strings.HelpWindowTitleBar);
        return;
      }
      ApplyImportedCurve(parsed.Value.points, parsed.Value.name);
    }

    void ImportFromJson(string json) {
      var parsed = FanService.ImportCurveFromJson(json);
      if (parsed == null) {
        DialogHelper.Error(Strings.FanCurveImportFailed, Strings.HelpWindowTitleBar);
        return;
      }
      ApplyImportedCurve(parsed.Value.points, parsed.Value.name);
    }

    void ApplyImportedCurve(List<(float temp, int rpm)> points, string name) {
      if (!_curveEditor.IsReady) return;
      if (_curveDragging) FinishCurveDrag(true);
      // 校验通过后只替换当前通道草稿，不落盘、不更新查表，且可撤销。
      var outcome = _curveEditor.ReplaceCurrentDraft(points);
      if (!outcome.Ok) {
        string message = CurveErrorMessage(outcome.Error);
        SetCurveFeedback(message, true);
        DialogHelper.Error(Strings.FanCurveImportFailed + "\n" + message, Strings.HelpWindowTitleBar);
        return;
      }
      SetCurveFeedback(Strings.FanCurveImportDraftDone, false);
      RenderCurveEditor(true);
      DialogHelper.Info(
          Strings.FanCurveImportSuccess + name + " (" + points.Count.ToString(CultureInfo.InvariantCulture) + ")\n" + Strings.FanCurveImportDraftDone,
          "OMEN X Hub");
    }

    void CleanCreekBtn_Click(object sender, RoutedEventArgs e) {
      bool legacy = OmenHardware.IsLegacyCleanCreekSupported();
      if (!legacy && !OmenHardware.IsCleanCreekSupported()) {
        DialogHelper.Info(Strings.CleanCreekUnsupported, Strings.Hint);
        return;
      }
      if (!DialogHelper.OkCancel(Strings.CleanCreekConfirmMessage, Strings.CleanCreekTitle)) return;
      int token = TrayService.TryBeginFanDustClean();
      if (token < 0) {
        DialogHelper.Info(Strings.CleanCreekBusy, Strings.Hint);
        return;
      }
      RunDustCleanTask(token, legacy);
    }

    // 清灰任务：独占窗口内只有逆转载荷；过热由 TrayService 登记中止，这里有序退出后转保护。
    void RunDustCleanTask(int token, bool legacy) {
      System.Threading.Tasks.Task.Run(async () => {
        try {
          bool started = legacy
            ? OmenHardware.SetLegacyCleanCreek(true)
            : TrayService.WriteFanDustCleanLevels();
          if (!FanDustCleanFlow.ShouldContinueCountdown(started)) {
            Logger.Warn("CleanCreek: start write failed; aborting immediately");
            return;
          }
          await RunDustCleaningCountdownAsync();
        } catch (Exception ex) {
          Logger.Error($"CleanCreek: {ex.Message}");
        } finally {
          if (legacy) {
            try { OmenHardware.SetLegacyCleanCreek(false); } catch (Exception ex) {
              Logger.Error($"CleanCreek restore: {ex.Message}");
            }
          }
          // 标准路径的恢复由 EndFanDustClean 统一下发当前目标；token 过期时不覆盖新状态。
          TrayService.EndFanDustClean(token);
        }
      });
    }

    // ponytail: 除尘 UI 反馈 —— 按钮禁用 + 状态文案每秒倒计时(UI 线程 Dispatcher 后台优先级),
    // 完成后恢复按钮与描述。除尘期间用户不再面对无响应的 30 秒黑盒。
    async System.Threading.Tasks.Task RunDustCleaningCountdownAsync() {
      // ponytail: 恢复时用进入前原文,而非固定 DustCleanDesc —— LoadConfigState 组合的
      // fan3 注释/DEBUG 不可用标注不能被一次除尘抹掉。Text 读取必须在 UI 线程内。
      string origDesc = null;
      await Dispatcher.InvokeAsync(() => {
        origDesc = CleanCreekDesc.Text;
        CleanCreekBtn.IsEnabled = false;
        CleanCreekDesc.Text = Strings.DustCleanRunning(30);
      });
      for (int remain = 29; remain >= 1; remain--) {
        if (TrayService.FanDustCleanAbortRequested) break; // 过热：有序结束清灰后转保护
        await System.Threading.Tasks.Task.Delay(1000);
        int r = remain;
        await Dispatcher.InvokeAsync(() => CleanCreekDesc.Text = Strings.DustCleanRunning(r));
      }
      await Dispatcher.InvokeAsync(() => {
        CleanCreekBtn.IsEnabled = true;
        CleanCreekDesc.Text = origDesc ?? Strings.DustCleanDesc;
      });
    }

    void SelectComboItem(ComboBox combo, string text) {
      foreach (ComboBoxItem item in combo.Items) {
        if (string.Equals(item.Content?.ToString(), text, StringComparison.Ordinal)) {
          item.IsSelected = true;
          return;
        }
      }
    }

    void SelectRpmComboItem(int rpm) {
      foreach (ComboBoxItem item in FanRpmCombo.Items) {
        if (item.Tag is int tagVal && tagVal == rpm) {
          item.IsSelected = true;
          return;
        }
      }
    }

    // ── 预设切换时同步应用风扇到硬件（不依赖 ThreadPool 异步 PresetManager.ApplyPresetHardware） ──
    void ApplyPresetFanConfig() {
      try {
        string fc = ConfigService.FanControl;
        string ft = ConfigService.FanTable;
        if (fc == "smart" || fc == "custom") {
          FanService.InitSmartFanState(ConfigService.SmartFanEmaAlpha);
          FanService.ApplyPresetCurve(ConfigService.Preset);
        } else if (fc == null || !(fc.Contains(" RPM") || fc.EndsWith("%") || fc.Contains("max"))) {
          FanService.LoadFanConfig(
            ft == "cool" ? "cool.txt"
            : ft == "balanced" ? "balanced.txt"
            : "silent.txt");
        }
        TrayService.ApplyFanSelection();
      } catch { }
    }

  }
}