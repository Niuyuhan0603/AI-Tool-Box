using AI_Tool_Box.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;

namespace AI_Tool_Box.Views;

/// <summary>
/// HtmlEditorPage 的演示文稿（pptx 类）增强部分：
/// 左侧幻灯片缩略图、背景（纯色/图片 + 取色器）、自由文本框、字体格式、
/// 鼠标绘制图形、翻页动画、插入 HTML 文件 / JS 演示程序。
/// 页面内能力通过注入 __hvx 脚本实现，宿主只负责取色回传、缩略图截图与文件选择。
/// </summary>
public sealed partial class HtmlEditorPage
{
    private bool _pptxWired;
    private bool _pptxBridgeHooked;
    private bool _thumbBusy;
    private bool _thumbPending;
    private int _thumbVersion;
    private int _pptxActiveIndex;
    private string? _pptxColorTarget = "bg";
    private string? _pendingBgImage;

    // 三栏布局：左图标轨 / 画布 / 右属性面板 + 左侧工具浮层
    private const double PptxToolsWidth = 320;
    private const double PropertyPaneWidth = 280;
    private const double AutoCollapseWidth = 1000;
    private const double RailWidth = 56;
    private const double RailCompactWidth = 40;
    private const double NarrowRailThreshold = 720;
    private const double BaseSlideWidth = 960;
    private const double BaseSlideHeight = 540;
    private const double FitPadding = 48;
    private const double ZoomMin = 10;
    private const double ZoomMax = 200;
    private bool _pptxToolsOpen;
    private bool _projectPaneOpen;
    private bool _propertyCollapsed;
    private bool _propertyAutoCollapsed;
    private bool _thumbPaneHidden;
    private bool _railHoverExpanded;
    private string _activeTool = string.Empty;

    // 沉浸模式：进入前的面板显隐与缩放模式
    private bool _immersive;
    private bool _immersivePrevPropertyCollapsed;
    private bool _immersivePrevPropertyAuto;
    private bool _immersivePrevThumbHidden;
    private bool _immersivePrevToolsOpen;
    private bool _immersivePrevProjectPaneOpen;
    private string _immersivePrevTool = string.Empty;
    private bool _immersivePrevZoomFit = true;
    private double _immersivePrevZoomPercent = 100;

    // 画布缩放：默认自动适应窗口（宽高同时约束），手动调整后记住百分比
    private double _zoomPercent = 100;
    private double _lastAppliedZoom = 100;
    private bool _zoomFit = true;
    private bool _zoomLoaded;
    private int _refitVersion;

    private readonly List<(Button Card, Border Frame)> _thumbCards = new();
    private int _thumbDragFrom = -1;

    private sealed record PptxSlideInfo(int Index, string Title);

    private sealed record PptxRect(
        double X, double Y, double W, double H,
        double Scale, double ViewportWidth, double PageWidth, double PageHeight);

    // ==================== 生命周期 / 显隐同步 ====================

    private async void OnPptxPageLoaded(object sender, RoutedEventArgs e)
    {
        LoadZoomSettings();

        if (!_pptxWired)
        {
            _pptxWired = true;
            KindChoices.SelectionChanged += OnPptxKindChanged;
            DocList.SelectionChanged += OnPptxDocChanged;
        }

        UpdateZoomLabel(_zoomFit ? _lastAppliedZoom : _zoomPercent);
        SyncPptxUi();
        WireOpsFab();
        await HookPptxBridgeAsync();
        RequestRefit();
    }

    private void OnPptxKindChanged(object? sender, SelectionChangedEventArgs e) => SyncPptxUi();

    private async void OnPptxDocChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_kind != HtmlProjectKind.Presentation) return;
        _ = EnsurePptxThumbsAsync();
        // 等待宿主把新文档写入编辑器后再抓取缩略图
        await Task.Delay(700);
        await RefreshSlideThumbsAsync();
        RequestRefit();
    }

    /// <summary>按项目类型切换左图标轨可见项、缩略图轨道与工具面板可用性。</summary>
    private void SyncPptxUi()
    {
        var isPptx = _kind == HtmlProjectKind.Presentation;
        var isSheet = _kind == HtmlProjectKind.Spreadsheet;

        RailNotesButton.Visibility = Vis(isPptx);
        RailLayoutButton.Visibility = Vis(isPptx);
        RailBackgroundButton.Visibility = Vis(isPptx);
        RailShapeButton.Visibility = Vis(isPptx);
        RailSheetButton.Visibility = Vis(isSheet);
        RailBorderButton.Visibility = Vis(!isPptx);
        AnimationTabButton.Visibility = Vis(isPptx);

        PptxToolsButton.Visibility = Visibility.Collapsed;
        PptxProjectButton.Visibility = Visibility.Visible;
        PptxToolsCloseButton.Visibility = Visibility.Visible;
        ToolsScroll.MaxHeight = double.PositiveInfinity;
        PptxLayoutButton.Visibility = Vis(isPptx);
        ImmersiveButton.Visibility = Vis(isPptx);

        if (!isPptx && _immersive)
        {
            ExitImmersive();
        }

        UpdateSlideThumbVisibility();
        ApplyPptxLayout(isPptx);

        if (isPptx)
        {
            _ = EnsurePptxThumbsAsync();
            // 进入演示文稿：自动收起属性面板与缩略图轨，画布吃满剩余空间
            if (!_immersive)
            {
                AutoMaximizePptxLayout();
            }
        }
        else
        {
            if (AnimationTabPanel.Visibility == Visibility.Visible)
            {
                CombineTabPanel.Visibility = Visibility.Visible;
                AnimationTabPanel.Visibility = Visibility.Collapsed;
                CombineTabButton.IsChecked = true;
                AnimationTabButton.IsChecked = false;
            }
            _thumbPaneHidden = false;
            UpdateSlideThumbVisibility();
            if (_propertyCollapsed && _propertyAutoCollapsed)
            {
                SetPropertyCollapsed(false, auto: false);
            }
            // 离开演示文稿类型时撤掉 16:9 编辑视图样式；xlsx 保留网格画布自己的尺寸与滚动。
            _ = DisablePptxEditChromeAsync(resetPaper: !isSheet);
            ClosePptxTools(immediate: true);
        }

        RequestRefit();
    }

    private async Task DisablePptxEditChromeAsync(bool resetPaper = true)
    {
        var core = Editor.CoreWebView2;
        if (core is null) return;
        try
        {
            var script = "window.__hvx && window.__hvx.disableEditChrome && window.__hvx.disableEditChrome();";
            if (resetPaper)
            {
                script += "\n(function(){var p=document.getElementById('paper');if(p){p.style.zoom='';p.style.width='';"
                          + "p.style.maxWidth='';p.style.boxSizing='';p.style.margin='';}})();";
            }
            await core.ExecuteScriptAsync(script);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "移除编辑视图分页样式失败");
        }
    }

    // ==================== 三栏布局 / 左侧工具浮层 ====================

    /// <summary>只有演示文稿、已生成缩略图且未被“自动最大化 / 沉浸模式”收起时才占用左侧 120 宽轨道。</summary>
    private void UpdateSlideThumbVisibility()
    {
        var show = _kind == HtmlProjectKind.Presentation
                   && _thumbCards.Count > 0
                   && !_thumbPaneHidden
                   && !_immersive;
        SlideThumbPane.Visibility = Vis(show);
    }

    /// <summary>底部页码：跟随缩略图数量与当前页。</summary>
    private void UpdatePageInfo()
    {
        var total = Math.Max(1, _thumbCards.Count);
        var current = Math.Clamp(_pptxActiveIndex, 0, total - 1);
        PageInfoText.Text = $"第 {current + 1} / {total} 页";
    }

    /// <summary>切换类型时同步布局：非 pptx 关闭浮层，pptx 保留当前面板。</summary>
    private void ApplyPptxLayout(bool isPptx)
    {
        if (!isPptx && _pptxToolsOpen)
        {
            ClosePptxTools(immediate: true);
        }
        else if (isPptx && _pptxToolsOpen)
        {
            ShowToolPanel(_activeTool);
        }
    }

    /// <summary>窄窗口时浮层铺满画布列；宽窗口（或沉浸模式）时保持固定宽贴左。</summary>
    private void ApplyPptxToolsResponsive()
    {
        if (ToolsPanel.Visibility != Visibility.Visible) return;
        if (_immersive)
        {
            ToolsPanel.Width = PptxToolsWidth;
            ToolsPanel.HorizontalAlignment = HorizontalAlignment.Left;
            return;
        }

        var narrow = RootGrid.ActualWidth > 0 && RootGrid.ActualWidth < AutoCollapseWidth;
        ToolsPanel.Width = narrow ? double.NaN : PptxToolsWidth;
        ToolsPanel.HorizontalAlignment = narrow ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
    }

    private void OnPptxRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = RootGrid.ActualWidth;
        if (width > 0 && width < AutoCollapseWidth && !_propertyCollapsed && !_immersive)
        {
            SetPropertyCollapsed(true, auto: true);
        }
        else if (width >= AutoCollapseWidth && _kind != HtmlProjectKind.Presentation
                 && _propertyCollapsed && _propertyAutoCollapsed && !_immersive)
        {
            // 非演示文稿保留上一轮“窄窗口自动收起、放宽后自动展开”的行为
            SetPropertyCollapsed(false, auto: true);
        }

        UpdateRailWidth();
        ApplyPptxToolsResponsive();
        RequestRefit();
    }

    /// <summary>
    /// 演示文稿默认布局：收起右侧属性面板与缩略图轨，只留图标轨，
    /// 让画布拿到最大可用宽高（缩放由 RequestRefit 按可用区域重算）。
    /// </summary>
    private void AutoMaximizePptxLayout()
    {
        if (_immersive || _kind != HtmlProjectKind.Presentation) return;

        ClosePptxTools(immediate: true);
        _thumbPaneHidden = RootGrid.ActualWidth > 0 && RootGrid.ActualWidth < NarrowRailThreshold;
        UpdateSlideThumbVisibility();
        SetPropertyCollapsed(true, auto: true);
        UpdateRailWidth();
        RequestRefit();
    }

    /// <summary>图标轨宽度：常规 56；窄窗口（&lt;720）默认收成 40，悬停临时展开到 56。</summary>
    private void UpdateRailWidth()
    {
        if (_immersive)
        {
            RailColumn.Width = new GridLength(0);
            return;
        }

        var narrow = _kind == HtmlProjectKind.Presentation
                     && RootGrid.ActualWidth > 0
                     && RootGrid.ActualWidth < NarrowRailThreshold;
        var width = narrow ? (_railHoverExpanded ? RailWidth : RailCompactWidth) : RailWidth;
        if (Math.Abs(RailColumn.Width.Value - width) > 0.5)
        {
            RailColumn.Width = new GridLength(width);
        }

        ToolRailScroll.Padding = width <= RailCompactWidth + 0.5
            ? new Thickness(0, 4, 0, 4)
            : new Thickness(3, 4, 3, 4);
    }

    private void OnToolRailPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (_immersive || _kind != HtmlProjectKind.Presentation) return;
        if (RootGrid.ActualWidth >= NarrowRailThreshold) return;
        _railHoverExpanded = true;
        UpdateRailWidth();
        RequestRefit();
    }

    private void OnToolRailPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_immersive || _kind != HtmlProjectKind.Presentation) return;
        if (RootGrid.ActualWidth >= NarrowRailThreshold) return;
        _railHoverExpanded = false;
        UpdateRailWidth();
        RequestRefit();
    }

    // ==================== 布局下拉 ====================

    private void OnLayoutShowThumbsClick(object sender, RoutedEventArgs e)
    {
        _thumbPaneHidden = false;
        UpdateSlideThumbVisibility();
        _ = EnsurePptxThumbsAsync();
        RequestRefit();
    }

    private void OnLayoutShowPropertiesClick(object sender, RoutedEventArgs e)
        => SetPropertyCollapsed(false, auto: false);

    private void OnLayoutShowAllClick(object sender, RoutedEventArgs e)
    {
        _thumbPaneHidden = false;
        UpdateSlideThumbVisibility();
        _ = EnsurePptxThumbsAsync();
        SetPropertyCollapsed(false, auto: false);
    }

    private void OnLayoutResetClick(object sender, RoutedEventArgs e) => AutoMaximizePptxLayout();

    // ==================== 沉浸模式 ====================

    private void OnEnterImmersiveClick(object sender, RoutedEventArgs e) => EnterImmersive();

    private void OnExitImmersiveClick(object sender, RoutedEventArgs e) => ExitImmersive();

    private void OnPptxImmersiveAcceleratorInvoked(
        KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (_kind != HtmlProjectKind.Presentation) return;
        args.Handled = true;
        ToggleImmersive();
    }

    private void OnPptxEscapeAcceleratorInvoked(
        KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!_immersive) return;
        args.Handled = true;
        ExitImmersive();
    }

    private void ToggleImmersive()
    {
        if (_kind != HtmlProjectKind.Presentation) return;
        if (_immersive) ExitImmersive();
        else EnterImmersive();
    }

    /// <summary>
    /// 沉浸模式：隐藏顶栏、底栏、图标轨、缩略图轨与属性面板，
    /// 只保留右上角“退出沉浸”与左下角悬浮球（均贴边 16px），画布按可用区域重算到最大。
    /// </summary>
    private void EnterImmersive()
    {
        if (_immersive || _kind != HtmlProjectKind.Presentation) return;
        _immersive = true;

        // 记录进入前的面板显隐与缩放模式，退出时恢复
        _immersivePrevPropertyCollapsed = _propertyCollapsed;
        _immersivePrevPropertyAuto = _propertyAutoCollapsed;
        _immersivePrevThumbHidden = _thumbPaneHidden;
        _immersivePrevToolsOpen = _pptxToolsOpen;
        _immersivePrevTool = _activeTool;
        _immersivePrevProjectPaneOpen = _projectPaneOpen;
        _immersivePrevZoomFit = _zoomFit;
        _immersivePrevZoomPercent = _zoomPercent;

        ClosePptxTools(immediate: true);
        if (_projectPaneOpen)
        {
            _projectPaneOpen = false;
            ProjectPane.Visibility = Visibility.Collapsed;
            PptxProjectButton.Content = "项目";
        }
        SetPropertyCollapsed(true, auto: false);
        _thumbPaneHidden = true;
        UpdateSlideThumbVisibility();
        ToolRail.Visibility = Visibility.Collapsed;
        RailColumn.Width = new GridLength(0);
        HeaderBar.Visibility = Visibility.Collapsed;
        FooterBar.Visibility = Visibility.Collapsed;
        MainGrid.ColumnSpacing = 0;
        RootGrid.Padding = new Thickness(0);
        RootGrid.RowSpacing = 0;
        ImmersiveOverlay.Visibility = Visibility.Visible;

        // 沉浸期间强制自动适应（退出时还原进入前的缩放）
        _zoomFit = true;
        ImmersiveExitButton.Focus(FocusState.Programmatic);
        SetImmersiveKeyRelayAsync(true);
        RootGrid.UpdateLayout();
        RequestRefit();
    }

    private void ExitImmersive()
    {
        if (!_immersive) return;
        _immersive = false;

        ImmersiveOverlay.Visibility = Visibility.Collapsed;
        HeaderBar.Visibility = Visibility.Visible;
        FooterBar.Visibility = Visibility.Visible;
        ToolRail.Visibility = Visibility.Visible;
        MainGrid.ColumnSpacing = 6;
        RootGrid.Padding = new Thickness(10, 8, 10, 8);
        RootGrid.RowSpacing = 8;

        _thumbPaneHidden = _immersivePrevThumbHidden;
        UpdateSlideThumbVisibility();
        SetPropertyCollapsed(_immersivePrevPropertyCollapsed, auto: _immersivePrevPropertyAuto);
        _railHoverExpanded = false;
        UpdateRailWidth();

        if (_immersivePrevToolsOpen) OpenPptxTools(_immersivePrevTool);
        else ClosePptxTools(immediate: true);

        if (_immersivePrevProjectPaneOpen)
        {
            _projectPaneOpen = true;
            ProjectPane.Visibility = Visibility.Visible;
            PptxProjectButton.Content = "收起项目";
        }

        _zoomFit = _immersivePrevZoomFit;
        _zoomPercent = _immersivePrevZoomPercent;
        SetImmersiveKeyRelayAsync(false);
        RootGrid.UpdateLayout();
        Editor.Focus(FocusState.Programmatic);
        RequestRefit();
    }

    /// <summary>把沉浸状态同步到页面内脚本：仅沉浸时转发 Esc，F11 始终转发。</summary>
    private async void SetImmersiveKeyRelayAsync(bool enabled)
    {
        try
        {
            if (!await TryInjectPptxHelperAsync()) return;
            var core = Editor.CoreWebView2;
            if (core is null) return;
            await core.ExecuteScriptAsync(
                $"window.__hvx && __hvx.setImmersiveKeys && __hvx.setImmersiveKeys({(enabled ? "true" : "false")});");
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "同步沉浸模式按键转发失败");
        }
    }

    // 沉浸悬浮球菜单：复用现有幻灯片 / 文本 / 媒体 / 背景能力
    private void OnImmersiveAddSlideClick(object sender, RoutedEventArgs e)
        => OnDeckSlideClick(ImmersiveFab, e);

    private void OnImmersiveDeleteSlideClick(object sender, RoutedEventArgs e)
        => OnDeleteSlideClick(ImmersiveFab, e);

    private void OnImmersiveTextBoxClick(object sender, RoutedEventArgs e)
        => OnInsertTextBoxClick(ImmersiveFab, e);

    private void OnImmersiveImageClick(object sender, RoutedEventArgs e)
        => _ = HandlePickMediaAsync("image");

    private void OnImmersiveBackgroundClick(object sender, RoutedEventArgs e)
    {
        _pptxToolsOpen = true;
        ToolsPanel.Visibility = Visibility.Visible;
        ApplyPptxToolsResponsive();
        ShowToolPanel("background");
        RequestRefit();
    }

    private async void OnImmersiveTransitionClick(object sender, RoutedEventArgs e)
    {
        var label = (sender as MenuFlyoutItem)?.Text ?? "淡入淡出";
        var name = label switch
        {
            "无" => "none",
            "滑动" => "slide",
            "马赛克" => "mosaic",
            "缩放" => "zoom",
            "3D 翻页" => "flip",
            _ => "fade",
        };

        if (!await TryInjectPptxHelperAsync()) return;
        var core = Editor.CoreWebView2;
        if (core is null) return;

        try
        {
            var payload = JsonSerializer.Serialize(new { scope = "current", start = 1, end = 1 });
            await core.ExecuteScriptAsync(
                $"__hvx.setTransition({JsonSerializer.Serialize(name)}, {payload})");
            StatusText.Text = $"已应用翻页动画：{label}（当前页）。";
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "沉浸模式应用翻页动画失败");
            StatusText.Text = $"应用翻页动画失败：{ex.Message}";
        }
    }

    // ==================== 左图标轨 / 工具面板 ====================

    private void OnRailToolClick(object sender, RoutedEventArgs e)
    {
        var tag = (sender as FrameworkElement)?.Tag as string ?? string.Empty;
        if (string.IsNullOrEmpty(tag)) return;

        if (_pptxToolsOpen && string.Equals(_activeTool, tag, StringComparison.Ordinal))
        {
            ClosePptxTools(immediate: false);
            return;
        }

        OpenPptxTools(tag);
    }

    private void OnTogglePptxToolsClick(object sender, RoutedEventArgs e)
    {
        if (_pptxToolsOpen) ClosePptxTools(immediate: false);
        else OpenPptxTools(_activeTool);
    }

    private void OnClosePptxToolsClick(object sender, RoutedEventArgs e) => ClosePptxTools(immediate: false);

    private void OpenPptxTools(string? tool)
    {
        _pptxToolsOpen = true;
        ToolsPanel.Visibility = Visibility.Visible;
        ApplyPptxToolsResponsive();
        ShowToolPanel(tool);
        RequestRefit();
    }

    private void ClosePptxTools(bool immediate)
    {
        _pptxToolsOpen = false;
        _activeTool = string.Empty;
        ToolsPanel.Visibility = Visibility.Collapsed;
        UpdateRailSelection();
        RequestRefit();
    }

    /// <summary>按图标 Tag 只显示一个分组面板；不可用的分组回落到当前类型的默认面板。</summary>
    private void ShowToolPanel(string? tool)
    {
        var tag = string.IsNullOrEmpty(tool) ? DefaultToolTag() : tool;
        if (!IsToolAvailable(tag)) tag = DefaultToolTag();
        _activeTool = tag;

        NotesPanel.Visibility = Vis(tag == "notes");
        LayoutPanel.Visibility = Vis(tag == "layout");
        UploadPanel.Visibility = Vis(tag == "upload");
        MediaPanel.Visibility = Vis(tag == "media");
        TextPanel.Visibility = Vis(tag == "text");
        ImagePanel.Visibility = Vis(tag == "image");
        AiPanel.Visibility = Vis(tag == "ai");
        BackgroundPanel.Visibility = Vis(tag == "background");
        WebPanel.Visibility = Vis(tag == "web");
        ShapePanel.Visibility = Vis(tag == "shape");
        SheetPanel.Visibility = Vis(tag == "sheet");
        BorderPanel.Visibility = Vis(tag == "border");

        ToolGroupTitle.Text = tag switch
        {
            "notes" => "备注",
            "layout" => "版式 / 幻灯片",
            "upload" => "上传 / 插入",
            "media" => "素材",
            "text" => "文本 / 段落",
            "image" => "图片",
            "ai" => "AI",
            "background" => "背景",
            "web" => "网页 / JS 演示程序",
            "shape" => "图形",
            "sheet" => "表格",
            "border" => "表格框线",
            _ => "工具面板",
        };

        UpdateRailSelection();
    }

    private string DefaultToolTag() => _kind switch
    {
        HtmlProjectKind.Presentation => "layout",
        HtmlProjectKind.Spreadsheet => "sheet",
        _ => "text",
    };

    private bool IsToolAvailable(string tag) => tag switch
    {
        "notes" or "layout" or "background" or "shape" => _kind == HtmlProjectKind.Presentation,
        "sheet" => _kind == HtmlProjectKind.Spreadsheet,
        "border" => _kind != HtmlProjectKind.Presentation,
        _ => true,
    };

    private void UpdateRailSelection()
    {
        var accent = new SolidColorBrush(Colors.DeepSkyBlue) { Opacity = 0.18 };
        var clear = new SolidColorBrush(Colors.Transparent);
        Button[] buttons =
        {
            RailNotesButton, RailLayoutButton, RailUploadButton, RailMediaButton,
            RailTextButton, RailImageButton, RailAiButton, RailBackgroundButton,
            RailWebButton, RailShapeButton, RailSheetButton, RailBorderButton,
        };

        foreach (var button in buttons)
        {
            var active = _pptxToolsOpen &&
                         string.Equals(button.Tag as string, _activeTool, StringComparison.Ordinal);
            button.Background = active ? accent : clear;
        }
    }

    private static Visibility Vis(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    // ==================== 右侧属性面板 ====================

    private void OnPropertyTabClick(object sender, RoutedEventArgs e)
    {
        var tag = (sender as FrameworkElement)?.Tag as string ?? "combine";
        var combine = !string.Equals(tag, "animation", StringComparison.Ordinal);
        CombineTabPanel.Visibility = Vis(combine);
        AnimationTabPanel.Visibility = Vis(!combine);
        CombineTabButton.IsChecked = combine;
        AnimationTabButton.IsChecked = !combine;
        RequestRefit();
    }

    private void OnTogglePropertyPaneClick(object sender, RoutedEventArgs e)
        => SetPropertyCollapsed(!_propertyCollapsed, auto: false);

    private void SetPropertyCollapsed(bool collapsed, bool auto)
    {
        _propertyCollapsed = collapsed;
        _propertyAutoCollapsed = collapsed && auto;
        PropertyColumn.Width = collapsed ? new GridLength(0) : new GridLength(PropertyPaneWidth);
        PropertyPane.Visibility = Vis(!collapsed);
        ShowPropertiesButton.Visibility = Vis(collapsed);
        RequestRefit();
    }

    // ==================== 项目栏浮层 ====================

    private void OnToggleProjectPaneClick(object sender, RoutedEventArgs e)
    {
        _projectPaneOpen = !_projectPaneOpen;
        ProjectPane.Visibility = Vis(_projectPaneOpen);
        PptxProjectButton.Content = _projectPaneOpen ? "收起项目" : "项目";
    }

    // ==================== 画布缩放（30%–200%） ====================

    private void OnZoomOutClick(object sender, RoutedEventArgs e) => AdjustZoom(-10);

    private void OnZoomInClick(object sender, RoutedEventArgs e) => AdjustZoom(10);

    private void OnZoomFitClick(object sender, RoutedEventArgs e)
    {
        _zoomFit = true;
        SaveZoomSettings();
        RequestRefit();
    }

    private void AdjustZoom(double delta)
    {
        var current = _zoomFit ? _lastAppliedZoom : _zoomPercent;
        _zoomFit = false;
        _zoomPercent = Math.Clamp(Math.Round(current + delta), ZoomMin, ZoomMax);
        SaveZoomSettings();
        RequestRefit();
    }

    /// <summary>
    /// 重新计算并应用幻灯片缩放。面板展开 / 收起、右栏折叠、窗口尺寸变化、进入沉浸后调用：
    /// 先经 DispatcherQueue 让出当前布局，再在页面内用双 requestAnimationFrame 等布局稳定，
    /// 最后按 EditorPane 的实际宽高写入 paper.style.zoom（宽高同时约束，保证整页可见且尽量大）。
    /// </summary>
    public void RequestRefit()
    {
        if (_kind == HtmlProjectKind.Spreadsheet) return;
        if (_thumbBusy) return;

        var version = ++_refitVersion;
        DispatcherQueue.TryEnqueue(() =>
        {
            _ = RefitAsync(version, 0);
        });
    }

    private async Task RefitAsync(int version, int attempt)
    {
        if (version != _refitVersion) return;

        var core = Editor.CoreWebView2;
        // 强制完成一次测量/排布，避免面板刚展开时读到上一帧的宽度
        EditorPane.UpdateLayout();
        var width = EditorPane.ActualWidth;
        var height = EditorPane.ActualHeight;
        if (core is null || width < 40 || height < 40)
        {
            if (attempt >= 10) return;
            await Task.Delay(50);
            if (version != _refitVersion) return;
            await RefitAsync(version, attempt + 1);
            return;
        }

        var percent = _zoomFit ? ComputeFitPercent(width, height) : _zoomPercent;
        percent = Math.Clamp(percent, ZoomMin, ZoomMax);
        _lastAppliedZoom = percent;
        UpdateZoomLabel(percent);

        try
        {
            var actual = await core.ExecuteScriptAsync(BuildRefitScript(percent, _zoomFit));
            if (double.TryParse(actual, NumberStyles.Float, CultureInfo.InvariantCulture, out var zoom))
            {
                _lastAppliedZoom = zoom;
                UpdateZoomLabel(zoom);
            }
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "应用幻灯片缩放失败");
        }
    }

    /// <summary>
    /// 自动最大化：可用宽高（扣除编辑器内边距与底部留白）分别对照 960×540 的 16:9 基准，
    /// 取较小比例，保证整页完整可见又能尽量大；结果限制在 30%–200%。
    /// </summary>
    private static double ComputeFitPercent(double editorWidth, double editorHeight)
    {
        var availW = Math.Max(160, editorWidth - FitPadding);
        var availH = Math.Max(120, editorHeight - FitPadding - 28);
        var scale = Math.Min(availW / BaseSlideWidth, availH / BaseSlideHeight);
        return Math.Clamp(Math.Round(scale * 100, 1), ZoomMin, ZoomMax);
    }

    /// <summary>页面内：固定 960 基准宽 + zoom，双 rAF 后应用，保证 16:9 与字号比例一致。</summary>
    private static string BuildRefitScript(double percent, bool fit)
    {
        return "window.__officeWorkspace ? window.__officeWorkspace.fit("
            + (fit ? "true" : "false") + "," + percent.ToString("0.##", CultureInfo.InvariantCulture) + ") : 100";
    }

    private void UpdateZoomLabel(double percent)
    {
        ZoomText.Text = $"{Math.Clamp(percent, ZoomMin, ZoomMax):0}%";
        ToolTipService.SetToolTip(ZoomText, _zoomFit
            ? "自动适应窗口（显示当前实际比例）；点 + / − 改为手动缩放"
            : "手动缩放；点“适应窗口”恢复自动适应");
    }

    private static string ZoomSettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AI-Tool-Box", "html_editor_zoom.json");

    private void LoadZoomSettings()
    {
        if (_zoomLoaded) return;
        _zoomLoaded = true;
        try
        {
            if (!File.Exists(ZoomSettingsPath)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(ZoomSettingsPath));
            if (doc.RootElement.TryGetProperty("mode", out var mode) && mode.ValueKind == JsonValueKind.String)
            {
                _zoomFit = !string.Equals(mode.GetString(), "manual", StringComparison.OrdinalIgnoreCase);
            }
            else if (doc.RootElement.TryGetProperty("fit", out var fit))
            {
                // 兼容旧版本设置：fit=false 视为手动
                _zoomFit = fit.ValueKind != JsonValueKind.False;
            }
            if (doc.RootElement.TryGetProperty("zoom", out var zoom) && zoom.TryGetDouble(out var value))
            {
                _zoomPercent = Math.Clamp(value, ZoomMin, ZoomMax);
            }
            _lastAppliedZoom = _zoomPercent;
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "读取幻灯片缩放设置失败");
        }
    }

    private void SaveZoomSettings()
    {
        try
        {
            var dir = Path.GetDirectoryName(ZoomSettingsPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            // 自动模式只记模式，不写死百分比；手动模式才记住具体数值
            var payload = _zoomFit
                ? JsonSerializer.Serialize(new { mode = "auto" })
                : JsonSerializer.Serialize(new { mode = "manual", zoom = _zoomPercent });
            File.WriteAllText(ZoomSettingsPath, payload);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "保存幻灯片缩放设置失败");
        }
    }

    private async Task EnsurePptxThumbsAsync()
    {
        if (!await TryInjectPptxHelperAsync()) return;
        if (_thumbCards.Count == 0)
        {
            await RefreshSlideThumbsAsync();
        }
    }

    /// <summary>等待 CoreWebView2 就绪后挂接待靠消息，并在 pptx 类型下首次生成缩略图。</summary>
    private async Task HookPptxBridgeAsync()
    {
        for (var i = 0; i < 60 && !_pptxBridgeHooked; i++)
        {
            if (Editor.CoreWebView2 is not null)
            {
                Editor.CoreWebView2.WebMessageReceived -= OnPptxWebMessage;
                Editor.CoreWebView2.WebMessageReceived += OnPptxWebMessage;
                _pptxBridgeHooked = true;
                break;
            }
            await Task.Delay(250);
        }

        if (!_pptxBridgeHooked) return;

        for (var i = 0; i < 20 && !_helperReady; i++)
        {
            await Task.Delay(250);
        }

        if (_kind == HtmlProjectKind.Presentation)
        {
            await EnsurePptxThumbsAsync();
        }
    }

    private async Task<bool> TryInjectPptxHelperAsync()
    {
        if (!_webReady || !_helperReady) return false;
        var core = Editor.CoreWebView2;
        if (core is null) return false;

        try
        {
            await core.ExecuteScriptAsync(PptxHelperScript);
            var probe = await core.ExecuteScriptAsync("typeof window.__hvx");
            return probe.Contains("object", StringComparison.Ordinal);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "注入演示增强脚本失败");
            return false;
        }
    }

    // ==================== 幻灯片缩略图 ====================

    private async void OnRefreshThumbsClick(object sender, RoutedEventArgs e)
    {
        await RefreshSlideThumbsAsync();
    }

    /// <summary>重新读取幻灯片并在 WebView 内逐页滚动截图；失败时退化为带页码的占位卡片。</summary>
    private async Task RefreshSlideThumbsAsync()
    {
        // 每次请求都提升版本号：已在进行的刷新会在下一页前自动放弃，随后再补一次
        _thumbVersion++;
        if (_thumbBusy)
        {
            _thumbPending = true;
            return;
        }

        if (!await TryInjectPptxHelperAsync())
        {
            StatusText.Text = "编辑器尚未就绪，请稍候再刷新缩略图。";
            return;
        }

        var core = Editor.CoreWebView2;
        if (core is null) return;

        _thumbBusy = true;
        var version = _thumbVersion;
        var savedScroll = 0.0;
        try
        {
            savedScroll = ParseNumber(await core.ExecuteScriptAsync("__hvx.scrollTop()"));
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "读取编辑器滚动位置失败");
        }

        try
        {
            var infoRaw = await core.ExecuteScriptAsync("__hvx.info()");
            var slides = ParseSlideInfo(infoRaw);
            if (slides.Count == 0) return;

            _thumbCards.Clear();
            SlideThumbPanel.Children.Clear();

            var rendered = 0;
            for (var i = 0; i < slides.Count; i++)
            {
                if (version != _thumbVersion) return;

                BitmapImage? image = null;
                if (i < 60)
                {
                    try
                    {
                        // 逐页滚动到页首；若整页高于可视区，页面内会临时缩小整页，保证截图完整且不跨页
                        await core.ExecuteScriptAsync($"__hvx.scrollToPage({i});");
                        await Task.Delay(140);
                        var rect = ParseRect(await core.ExecuteScriptAsync($"__hvx.rectOf({i})"));
                        if (rect is not null)
                        {
                            image = await CaptureThumbAsync(core, rect);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.Debug(ex, "生成第 {Index} 页缩略图失败", i);
                    }
                }

                if (image is not null) rendered++;
                AddThumbCard(i, slides[i].Title, image);
            }

            _pptxActiveIndex = Math.Clamp(_pptxActiveIndex, 0, slides.Count - 1);
            UpdateThumbHighlight();
            UpdateDeleteSlideButton(slides.Count);
            UpdateSlideThumbVisibility();
            UpdatePageInfo();

            StatusText.Text = rendered > 0
                ? $"幻灯片缩略图已更新：{slides.Count} 页（实时渲染 {rendered} 页）。"
                : $"幻灯片缩略图已更新：{slides.Count} 页（占位卡片：当前环境无法截图）。";
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "刷新幻灯片缩略图失败");
        }
        finally
        {
            // 中途被新请求打断时也要还原缩略图缩放与滚动位置
            try
            {
                await core.ExecuteScriptAsync("__hvx.endCapture();");
                await core.ExecuteScriptAsync(
                    $"__hvx.setScroll({savedScroll.ToString("0.##", CultureInfo.InvariantCulture)});");
                await core.ExecuteScriptAsync($"__hvx.setActive({Math.Max(0, _pptxActiveIndex)});");
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "缩略图刷新收尾失败");
            }

            _thumbBusy = false;
            UpdateSlideThumbVisibility();
            UpdatePageInfo();
            if (_thumbPending)
            {
                _thumbPending = false;
                _ = RefreshSlideThumbsAsync();
            }
            else
            {
                RequestRefit();
            }
        }
    }

    /// <summary>
    /// 截取一页的缩略图。缩放比例以“截图实际像素宽 / 页面视口 CSS 宽”反推，
    /// 避免 devicePixelRatio 与实际栅格化比例不一致导致的错位（错位会让相邻两页截到同一块画面）。
    /// 结果再按 16:9 裁剪，保证缩略图与幻灯片画布横宽比一致。
    /// </summary>
    private static async Task<BitmapImage?> CaptureThumbAsync(CoreWebView2 core, PptxRect rect)
    {
        using var png = new InMemoryRandomAccessStream();
        await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, png);
        if (png.Size == 0) return null;
        png.Seek(0);

        var decoder = await BitmapDecoder.CreateAsync(png);
        if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0) return null;

        var scale = rect.ViewportWidth > 0
            ? decoder.PixelWidth / rect.ViewportWidth
            : (rect.Scale <= 0 ? 1 : rect.Scale);
        if (double.IsNaN(scale) || double.IsInfinity(scale) || scale <= 0) scale = 1;

        var x = (uint)Math.Clamp((int)Math.Round(rect.X * scale), 0, (int)decoder.PixelWidth - 1);
        var y = (uint)Math.Clamp((int)Math.Round(rect.Y * scale), 0, (int)decoder.PixelHeight - 1);
        var w = (uint)Math.Max(1, Math.Min((int)Math.Round(rect.W * scale), (int)decoder.PixelWidth - (int)x));
        var h = (uint)Math.Max(1, Math.Min((int)Math.Round(rect.H * scale), (int)decoder.PixelHeight - (int)y));

        // 沿用真实设计页比例，4:3/竖屏导入不能强行裁为 16:9。
        var target = rect.PageHeight > 0 ? rect.PageWidth / rect.PageHeight : 16.0 / 9.0;
        if (w >= h * target)
        {
            w = (uint)Math.Max(1, Math.Round(h * target));
        }
        else
        {
            h = (uint)Math.Max(1, Math.Round(w / target));
        }
        w = (uint)Math.Min((int)w, (int)decoder.PixelWidth - (int)x);
        h = (uint)Math.Min((int)h, (int)decoder.PixelHeight - (int)y);

        var transform = new BitmapTransform
        {
            Bounds = new BitmapBounds { X = x, Y = y, Width = w, Height = h },
        };

        using var software = await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            transform,
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage);

        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        encoder.SetSoftwareBitmap(software);
        await encoder.FlushAsync();
        output.Seek(0);

        var image = new BitmapImage();
        await image.SetSourceAsync(output);
        return image;
    }

    private void AddThumbCard(int index, string title, BitmapImage? image)
    {
        // 缩略图固定 16:9（与幻灯片画布一致），Image 用 Uniform 保证不拉伸变形
        const double thumbWidth = 96;
        const double thumbHeight = 54;

        var frame = new Border
        {
            BorderThickness = new Thickness(2),
            BorderBrush = new SolidColorBrush(Colors.Transparent),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(2),
        };

        var stack = new StackPanel { Spacing = 3 };
        if (image is not null)
        {
            stack.Children.Add(new Image
            {
                Source = image,
                Width = thumbWidth,
                Height = thumbHeight,
                Stretch = Stretch.Uniform,
            });
        }
        else
        {
            stack.Children.Add(new Border
            {
                Width = thumbWidth,
                Height = thumbHeight,
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 24, 34, 44)),
                CornerRadius = new CornerRadius(3),
                Child = new TextBlock
                {
                    Text = $"第 {index + 1} 页",
                    Foreground = new SolidColorBrush(Colors.LightCyan),
                    FontSize = 12,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            });
        }

        stack.Children.Add(new TextBlock
        {
            Text = $"⠿ 第 {index + 1} 页 · {title}",
            FontSize = 11,
            MaxWidth = 92,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        frame.Child = stack;

        var button = new Button
        {
            Content = frame,
            Tag = index,
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Colors.Transparent),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            CanDrag = true,
            AllowDrop = true,
        };
        button.Click += OnThumbClick;
        button.DragStarting += (_, args) =>
        {
            _thumbDragFrom = index;
            args.Data.RequestedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
        };
        button.DragOver += (_, args) =>
        {
            args.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
            args.DragUIOverride.IsCaptionVisible = true;
            args.DragUIOverride.Caption = "拖动调整页序";
        };
        button.Drop += OnThumbDrop;

        SlideThumbPanel.Children.Add(button);
        _thumbCards.Add((button, frame));
    }

    private async void OnThumbDrop(object sender, DragEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: int to }) return;
        var from = _thumbDragFrom;
        _thumbDragFrom = -1;
        if (from < 0 || from == to) return;
        try
        {
            await RunScriptAsync($"window.__hv && window.__hv.moveSlide({from}, {to})");
            _pptxActiveIndex = to;
            await RefreshSlideThumbsAsync();
            StatusText.Text = $"已把第 {from + 1} 页移动到第 {to + 1} 页。";
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "拖动排序幻灯片失败");
        }
    }

    private async void OnThumbClick(object sender, RoutedEventArgs e)
    {        if (sender is not FrameworkElement { Tag: int index }) return;
        _pptxActiveIndex = index;
        UpdateThumbHighlight();
        // 翻页保留用户打开的缩略图和属性栏，不再每点击一页就收起导航。
        RequestRefit();

        try
        {
            var core = Editor.CoreWebView2;
            if (core is not null)
            {
                await core.ExecuteScriptAsync($"__hvx.goto({index}, false);");
            }
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "切换到第 {Index} 页失败", index);
        }
    }

    private void UpdateThumbHighlight()
    {
        var accent = new SolidColorBrush(Colors.DeepSkyBlue);
        var none = new SolidColorBrush(Colors.Transparent);
        for (var i = 0; i < _thumbCards.Count; i++)
        {
            _thumbCards[i].Frame.BorderBrush = i == _pptxActiveIndex ? accent : none;
        }
        UpdatePageInfo();
    }

    // ==================== 删除当前页 ====================

    /// <summary>
    /// 删除当前幻灯片：确认 → 移除对应 section → 重算页数 → 刷新缩略图 → 切到相邻页 → 立即保存。
    /// 页数以页面内 section.slide 统计为准，删除后始终至少保留一页。
    /// </summary>
    private async void OnDeleteSlideClick(object sender, RoutedEventArgs e)
    {
        if (_kind != HtmlProjectKind.Presentation) return;
        if (!await TryInjectPptxHelperAsync())
        {
            StatusText.Text = "编辑器尚未就绪，请稍候再试。";
            return;
        }

        var core = Editor.CoreWebView2;
        if (core is null) return;

        int count;
        try
        {
            count = (int)ParseNumber(await core.ExecuteScriptAsync("__hvx.count()"));
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "读取幻灯片页数失败");
            StatusText.Text = $"读取幻灯片页数失败：{ex.Message}";
            return;
        }

        if (count <= 1)
        {
            UpdateDeleteSlideButton(count);
            StatusText.Text = "至少保留一页，无法删除。";
            return;
        }

        var index = Math.Clamp(_pptxActiveIndex, 0, count - 1);
        try
        {
            // 以页面内真实光标/当前页为准，缩略图选中项仅作兜底
            var live = (int)ParseNumber(await core.ExecuteScriptAsync("__hvx.cur()"));
            if (live >= 0 && live < count) index = live;
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "读取当前页索引失败，改用缩略图选中页");
        }

        var dialog = new ContentDialog
        {
            Title = "删除幻灯片",
            Content = $"确定删除第 {index + 1} 页？此操作不可撤销。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };

        ContentDialogResult result;
        try
        {
            result = await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "显示删除确认对话框失败");
            return;
        }
        if (result != ContentDialogResult.Primary) return;

        try
        {
            var remaining = (int)ParseNumber(await core.ExecuteScriptAsync($"__hvx.removePage({index})"));
            if (remaining <= 0)
            {
                StatusText.Text = "删除失败：当前文档没有可删除的幻灯片。";
                await RefreshSlideThumbsAsync();
                return;
            }

            // 删最后一页则切到新的最后一页，否则停在被删位置（即原下一页）
            _pptxActiveIndex = Math.Min(index, remaining - 1);
            await core.ExecuteScriptAsync($"__hvx.goto({_pptxActiveIndex}, true);");
            await RefreshSlideThumbsAsync();
            await SaveCurrentDocumentAsync(silent: true);
            StatusText.Text = $"已删除第 {index + 1} 页，当前共 {remaining} 页（已自动保存）。";
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "删除幻灯片失败");
            StatusText.Text = $"删除幻灯片失败：{ex.Message}";
        }
    }

    private void UpdateDeleteSlideButton(int pageCount)
    {
        var canDelete = pageCount > 1;
        DeleteSlideButton.IsEnabled = canDelete;
        ToolTipService.SetToolTip(DeleteSlideButton,
            canDelete ? "删除当前页（需确认，不可撤销）" : "至少保留一页");
    }

    // ==================== 背景（纯色 / 图片 / 范围） ====================

    private void OnBgTypeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (BgImageRow is null || BgTypeBox is null) return;
        BgImageRow.Visibility = BgTypeBox.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnBgScopeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (BgStartBox is null || BgEndBox is null || BgScopeBox is null) return;
        var range = BgScopeBox.SelectedIndex == 2;
        BgStartBox.Visibility = range ? Visibility.Visible : Visibility.Collapsed;
        BgEndBox.Visibility = range ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnPickBgImageClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            foreach (var ext in new[] { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp" })
            {
                picker.FileTypeFilter.Add(ext);
            }

            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            var info = new FileInfo(file.Path);
            if (info.Length > 12 * 1024 * 1024)
            {
                StatusText.Text = "图片过大（>12MB），请压缩后再作为背景。";
                return;
            }

            var bytes = await File.ReadAllBytesAsync(file.Path);
            _pendingBgImage = $"data:{ImageMime(file.Path)};base64,{Convert.ToBase64String(bytes)}";
            BgImageText.Text = file.Name;
            BgTypeBox.SelectedIndex = 1;
            StatusText.Text = $"背景图片已就绪：{file.Name}，点击“应用背景”生效（图片内嵌保存）。";
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "选择背景图片失败");
            StatusText.Text = $"选择背景图片失败：{ex.Message}";
        }
    }

    private async void OnApplyBackgroundClick(object sender, RoutedEventArgs e) => await ApplyBackgroundAsync();

    private async Task ApplyBackgroundAsync()
    {
        if (_kind != HtmlProjectKind.Presentation)
        {
            StatusText.Text = "请先切换到“演示文稿 · pptx 能力集”。";
            return;
        }

        if (!await TryInjectPptxHelperAsync())
        {
            StatusText.Text = "编辑器尚未就绪，请稍候再试。";
            return;
        }

        var core = Editor.CoreWebView2;
        if (core is null) return;

        var (scope, start, end) = ReadScope();
        string mode;
        string value;
        if (BgTypeBox.SelectedIndex == 1)
        {
            if (string.IsNullOrEmpty(_pendingBgImage))
            {
                StatusText.Text = "请先点击“选择图片…”选取背景图片。";
                return;
            }
            mode = "image";
            value = _pendingBgImage;
        }
        else
        {
            mode = "color";
            value = ToHex(BgColorPicker.Color);
        }

        try
        {
            var payload = JsonSerializer.Serialize(new { mode, value, scope, start, end });
            var result = await core.ExecuteScriptAsync($"__hvx.setBackground({payload})");
            StatusText.Text = $"背景已应用（{ScopeLabel(scope)}，{ParseNumber(result):0} 页）。记得点击“保存”。";
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "应用背景失败");
            StatusText.Text = $"应用背景失败：{ex.Message}";
        }
    }

    private async void OnClearBackgroundClick(object sender, RoutedEventArgs e)
    {
        if (!await TryInjectPptxHelperAsync())
        {
            StatusText.Text = "编辑器尚未就绪，请稍候再试。";
            return;
        }

        var core = Editor.CoreWebView2;
        if (core is null) return;

        var (scope, start, end) = ReadScope();
        try
        {
            var payload = JsonSerializer.Serialize(new { scope, start, end });
            var result = await core.ExecuteScriptAsync($"__hvx.clearBackground({payload})");
            StatusText.Text = $"已清除背景（{ScopeLabel(scope)}，{ParseNumber(result):0} 页）。";
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "清除背景失败");
            StatusText.Text = $"清除背景失败：{ex.Message}";
        }
    }

    private (string Scope, int Start, int End) ReadScope()
    {
        var scope = BgScopeBox.SelectedIndex switch
        {
            1 => "all",
            2 => "range",
            _ => "current",
        };
        var start = ClampPage(BgStartBox.Value);
        var end = Math.Max(start, ClampPage(BgEndBox.Value));
        return (scope, start, end);
    }

    private (string Scope, int Start, int End) ReadAnimScope()
    {
        var scope = AnimScopeBox.SelectedIndex switch
        {
            1 => "all",
            2 => "range",
            _ => "current",
        };
        var start = ClampPage(AnimStartBox.Value);
        var end = Math.Max(start, ClampPage(AnimEndBox.Value));
        return (scope, start, end);
    }

    private static int ClampPage(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return 1;
        return (int)Math.Max(1, Math.Min(9999, Math.Round(value)));
    }

    private static string ScopeLabel(string scope) => scope switch
    {
        "all" => "全部页",
        "range" => "指定页范围",
        _ => "当前页",
    };

    // ==================== 取色器 ====================

    private async void OnPptxEyedropperClick(object sender, RoutedEventArgs e)
    {
        _pptxColorTarget = (sender as FrameworkElement)?.Tag as string ?? "bg";

        if (!await TryInjectPptxHelperAsync())
        {
            StatusText.Text = "编辑器尚未就绪，请稍候再试。";
            return;
        }

        var core = Editor.CoreWebView2;
        if (core is null) return;

        try
        {
            await core.ExecuteScriptAsync("__hvx.beginSampleColor();");
            StatusText.Text = "取色模式：请在画布中点击要取色的元素（Esc 取消）。";
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "启动取色器失败");
            StatusText.Text = $"启动取色器失败：{ex.Message}";
        }
    }

    private void OnPptxWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeEl)) return;
            var type = typeEl.GetString();

            if (type == "pptx-key")
            {
                // 页面内转发 F11 / Esc（焦点在 WebView 时 XAML 快捷键收不到）
                var key = root.TryGetProperty("key", out var keyEl) ? keyEl.GetString() : null;
                if (key == "F11") ToggleImmersive();
                else if (key == "Escape" && _immersive) ExitImmersive();
                return;
            }

            if (type != "pptx-color") return;

            var hex = root.TryGetProperty("color", out var colorEl) ? colorEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(hex))
            {
                StatusText.Text = "未取到颜色，已取消。";
                return;
            }

            if (_pptxColorTarget == "font")
            {
                FontColorPicker.Color = ParseHex(hex);
            }
            else
            {
                BgColorPicker.Color = ParseHex(hex);
            }
            StatusText.Text = $"已取色：{hex}";
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "处理演示取色消息失败");
        }
    }

    // ==================== 文字 / 字体 / 文本框 ====================

    private async void OnApplyFontClick(object sender, RoutedEventArgs e)
    {
        if (!await TryInjectPptxHelperAsync())
        {
            StatusText.Text = "编辑器尚未就绪，请稍候再试。";
            return;
        }

        var core = Editor.CoreWebView2;
        if (core is null) return;

        try
        {
            var raw = FontSizeBox.Value;
            var size = double.IsNaN(raw) || raw < 8 || raw > 200 ? 28 : raw;
            await core.ExecuteScriptAsync(
                $"__hvx.applyFontSize({size.ToString("0.##", CultureInfo.InvariantCulture)})");

            var family = FontFamilyBox.SelectedValue as string;
            if (!string.IsNullOrEmpty(family))
            {
                await core.ExecuteScriptAsync($"__hvx.applyFontFamily({JsonSerializer.Serialize(family)})");
            }

            StatusText.Text = string.IsNullOrEmpty(family)
                ? $"已应用字号：{size:0} px（选中文字或当前光标位置）。"
                : $"已应用字号 {size:0} px、字体 {family}。";
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "应用字体失败");
            StatusText.Text = $"应用字体失败：{ex.Message}";
        }
    }

    private async void OnApplyFontColorClick(object sender, RoutedEventArgs e)
    {
        var hex = ToHex(FontColorPicker.Color);
        await RunScriptAsync($"__hvx.applyForeColor({JsonSerializer.Serialize(hex)});");
        StatusText.Text = $"已应用文字颜色：{hex}。";
    }

    private async void OnPptxCommandClick(object sender, RoutedEventArgs e)
    {
        var name = (sender as FrameworkElement)?.Tag as string;
        if (string.IsNullOrEmpty(name)) return;
        await RunScriptAsync($"__hvx.cmd({JsonSerializer.Serialize(name)});");
    }

    private async void OnInsertTextBoxClick(object sender, RoutedEventArgs e)
    {
        await RunScriptAsync("__hvx.addTextBox();");
        StatusText.Text = "已插入自由文本框：拖动顶部“⠿ 拖动”移动，拖右下角缩放，双击正文编辑。";
    }

    // ==================== 图形绘制 ====================

    private async void OnDrawShapeClick(object sender, RoutedEventArgs e)
    {
        var kind = (sender as FrameworkElement)?.Tag as string;
        if (string.IsNullOrEmpty(kind)) return;

        if (!await TryInjectPptxHelperAsync())
        {
            StatusText.Text = "编辑器尚未就绪，请稍候再试。";
            return;
        }

        var core = Editor.CoreWebView2;
        if (core is null) return;

        var color = ShapeColorBox.SelectedValue as string ?? "#00C8E0";
        try
        {
            await core.ExecuteScriptAsync(
                $"__hvx.beginDraw({JsonSerializer.Serialize(kind)}, {JsonSerializer.Serialize(color)});");
            StatusText.Text = "绘制模式：在画布上按住鼠标拖拽；按 Esc 取消。";
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "启动图形绘制失败");
            StatusText.Text = $"启动图形绘制失败：{ex.Message}";
        }
    }

    // ==================== 翻页动画 ====================

    private void OnAnimScopeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AnimStartBox is null || AnimEndBox is null || AnimScopeBox is null) return;
        var range = AnimScopeBox.SelectedIndex == 2;
        AnimStartBox.Visibility = range ? Visibility.Visible : Visibility.Collapsed;
        AnimEndBox.Visibility = range ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnApplyTransitionClick(object sender, RoutedEventArgs e)
    {
        if (!await TryInjectPptxHelperAsync())
        {
            StatusText.Text = "编辑器尚未就绪，请稍候再试。";
            return;
        }

        var core = Editor.CoreWebView2;
        if (core is null) return;

        var name = AnimBox.SelectedValue as string ?? "fade";
        var (scope, start, end) = ReadAnimScope();
        try
        {
            var payload = JsonSerializer.Serialize(new { scope, start, end });
            var result = await core.ExecuteScriptAsync(
                $"__hvx.setTransition({JsonSerializer.Serialize(name)}, {payload})");
            StatusText.Text = $"翻页动画已应用（{name}，{ScopeLabel(scope)}，{ParseNumber(result):0} 页）。";
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "应用翻页动画失败");
            StatusText.Text = $"应用翻页动画失败：{ex.Message}";
        }
    }

    // ==================== 网页 / JS 演示程序 ====================

    private async void OnInsertHtmlFileClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            picker.FileTypeFilter.Add(".html");
            picker.FileTypeFilter.Add(".htm");

            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            var info = new FileInfo(file.Path);
            if (info.Length > 4 * 1024 * 1024)
            {
                StatusText.Text = "HTML 文件过大（>4MB），请精简后再插入。";
                return;
            }

            var html = await File.ReadAllTextAsync(file.Path);
            var snippet = BuildFrameSnippet(html);
            await RunScriptAsync($"__hvx.insertIntoPage({JsonSerializer.Serialize(snippet)});");
            StatusText.Text = $"已插入 HTML 文件：{file.Name}（以 srcdoc 内嵌，随文档保存）。";
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "插入 HTML 文件失败");
            StatusText.Text = $"插入 HTML 文件失败：{ex.Message}";
        }
    }

    private async void OnInsertJsDemoClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var presets = new[]
            {
                "Canvas 粒子动画（离线，无外链）",
                "anime.js 动画（需联网 CDN）",
                "p5.js 画布（需联网 CDN）",
            };

            var box = new ComboBox { Header = "演示程序", MinWidth = 320 };
            foreach (var preset in presets) box.Items.Add(preset);
            box.SelectedIndex = 0;

            var hint = new TextBlock
            {
                Text = "演示程序以 iframe(srcdoc) 内嵌到当前页；导出 HTML 后仍可独立运行。",
                FontSize = 12,
                Opacity = 0.75,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 360,
            };

            var panel = new StackPanel { Spacing = 10 };
            panel.Children.Add(box);
            panel.Children.Add(hint);

            var dialog = new ContentDialog
            {
                Title = "插入 JS 演示程序",
                Content = panel,
                PrimaryButtonText = "插入",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            var doc = box.SelectedIndex switch
            {
                1 => AnimeDemoDoc,
                2 => P5DemoDoc,
                _ => CanvasDemoDoc,
            };
            var snippet = BuildFrameSnippet(doc);
            await RunScriptAsync($"__hvx.insertIntoPage({JsonSerializer.Serialize(snippet)});");
            StatusText.Text = $"已插入 JS 演示程序：{presets[Math.Max(0, box.SelectedIndex)]}。";
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "插入 JS 演示程序失败");
            StatusText.Text = $"插入 JS 演示程序失败：{ex.Message}";
        }
    }

    /// <summary>把一整份 HTML 文档编码进 iframe.srcdoc，使内容随主文档保存/导出。</summary>
    private static string BuildFrameSnippet(string html)
    {
        var encoded = WebUtility.HtmlEncode(html ?? string.Empty);
        return "<iframe class=\"hv-frame\" style=\"width:100%;height:420px;border:1px solid #99A3AD;"
            + "border-radius:8px;background:#fff\" srcdoc=\"" + encoded + "\"></iframe><p><br></p>";
    }

    // ==================== 解析 / 颜色工具 ====================

    private static List<PptxSlideInfo> ParseSlideInfo(string? raw)
    {
        var list = new List<PptxSlideInfo>();
        var json = UnwrapScriptString(raw);
        if (string.IsNullOrWhiteSpace(json)) return list;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var index = item.TryGetProperty("index", out var i) && i.TryGetInt32(out var n) ? n : list.Count;
                var title = item.TryGetProperty("title", out var t) ? (t.GetString() ?? string.Empty) : string.Empty;
                list.Add(new PptxSlideInfo(index, title));
            }
        }
        catch (JsonException)
        {
            // 忽略：非预期格式时退化为空列表
        }
        return list;
    }

    private static PptxRect? ParseRect(string? raw)
    {
        var json = UnwrapScriptString(raw);
        if (string.IsNullOrWhiteSpace(json) || json == "null") return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            return new PptxRect(
                GetDouble(r, "x"), GetDouble(r, "y"),
                GetDouble(r, "w"), GetDouble(r, "h"),
                GetDouble(r, "scale"),
                GetDouble(r, "vw"),
                GetDouble(r, "pageW"), GetDouble(r, "pageH"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static double GetDouble(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.TryGetDouble(out var d) ? d : 0;

    /// <summary>ExecuteScriptAsync 返回的是“字符串的 JSON 形式”，需先解包。</summary>
    private static string? UnwrapScriptString(string? raw)
    {
        if (string.IsNullOrEmpty(raw) || raw == "null") return null;
        try
        {
            return JsonSerializer.Deserialize<string>(raw);
        }
        catch (JsonException)
        {
            return raw;
        }
    }

    private static double ParseNumber(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : 0;
    }

    private static Windows.UI.Color ParseHex(string? hex)
    {
        var s = (hex ?? string.Empty).Trim().TrimStart('#');
        if (s.Length == 3)
        {
            s = new string(new[] { s[0], s[0], s[1], s[1], s[2], s[2] });
        }
        if (s.Length == 8)
        {
            s = s.Substring(2);
        }

        if (s.Length != 6 || !int.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v))
        {
            return Windows.UI.Color.FromArgb(255, 255, 255, 255);
        }

        return Windows.UI.Color.FromArgb(
            255,
            (byte)((v >> 16) & 0xFF),
            (byte)((v >> 8) & 0xFF),
            (byte)(v & 0xFF));
    }

    private static string ToHex(Windows.UI.Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    private static string ImageMime(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".bmp" => "image/bmp",
        ".webp" => "image/webp",
        ".svg" => "image/svg+xml",
        _ => "image/jpeg",
    };

    // ==================== 页面内演示增强脚本（__hvx） ====================

    private const string PptxHelperScript = """
(function () {
  if (window.__hvx && window.__hvx.version >= 3) {
    if (window.__hvx.ensureEditChrome) window.__hvx.ensureEditChrome();
    return;
  }
  var paper = document.getElementById('paper');
  if (!paper) return;

  /* 按键转发：F11 切换沉浸模式；沉浸模式下 Esc 退出。
     焦点通常在 WebView 内容里，XAML 快捷键收不到，因此由页面 postMessage 给宿主。 */
  var immersiveKeys = false;
  function postKey(key) {
    try {
      if (window.chrome && window.chrome.webview) {
        window.chrome.webview.postMessage({ type: 'pptx-key', key: key });
      }
    } catch (e) { }
  }
  document.addEventListener('keydown', function (e) {
    if (e.key === 'F11') { e.preventDefault(); postKey('F11'); return; }
    if (immersiveKeys && e.key === 'Escape') { e.preventDefault(); postKey('Escape'); }
  }, true);
  function setImmersiveKeys(on) { immersiveKeys = !!on; return immersiveKeys; }

  var active = 0;
  var baseStyle = document.getElementById('hvx-base-style');
  if (!baseStyle) {
    baseStyle = document.createElement('style');
    baseStyle.id = 'hvx-base-style';
    baseStyle.textContent = '.hvx-textbox{box-shadow:0 2px 8px rgba(0,0,0,.12)}'
      + '.hvx-textbox:hover{border-color:#00C8E0}';
    (document.head || document.documentElement).appendChild(baseStyle);
  }

  /* 编辑视图专用样式：16:9 画布 + 页间分界线 + 页码角标。
     只注入到 head，不写进 #paper，因此 getContent()/导出拿到的 HTML 不受影响。 */
  var EDIT_CSS = '#paper{counter-reset:hvx-page}'
    + '#paper section.slide{position:relative!important;box-sizing:border-box!important;'
    + 'width:100%!important;max-width:100%!important;height:auto!important;min-height:0!important;'
    + 'aspect-ratio:16/9!important;margin:0 0 28px 0!important;padding:26px 30px!important;'
    + 'overflow:auto;background:#fff;border:1px solid #C6D4E2!important;border-radius:10px!important;'
    + 'box-shadow:0 8px 22px rgba(10,25,40,.18);counter-increment:hvx-page;'
    + 'line-break:strict;word-break:normal;overflow-wrap:break-word;}'
    + '#paper section.slide:last-child{margin-bottom:12px!important}'
    + '#paper section.slide::before{content:"第 " counter(hvx-page) " 页";position:absolute;'
    + 'top:8px;right:10px;padding:2px 8px;font:12px/18px "Segoe UI","Microsoft YaHei",sans-serif;'
    + 'color:#0B6C7C;background:#E6F7FB;border:1px solid #B7DDE5;border-radius:10px;'
    + 'pointer-events:none;user-select:none;z-index:2}';

  var ring = null;
  function ensureRing() {
    if (ring && ring.parentNode) return ring;
    ring = document.createElement('div');
    ring.id = 'hvx-page-ring';
    ring.style.cssText = 'position:fixed;left:0;top:0;width:0;height:0;border:2px solid #00C8E0;'
      + 'border-radius:12px;pointer-events:none;opacity:0;z-index:9993;'
      + 'box-shadow:0 0 0 3px rgba(0,200,224,.18);'
      + 'transition:opacity .15s,left .15s,top .15s,width .15s,height .15s';
    document.body.appendChild(ring);
    return ring;
  }

  /* 当前页高亮环：已弃用（窗口内一次只编辑一页，高亮框无法实时跟随缩放且遮挡内容）。
     保留函数与 __hvx.ring 接口，避免宿主脚本调用报错。 */
  function updateRing() {
    if (ring) ring.style.opacity = '0';
    return;
  }

  function ensureEditChrome() {
    var st = document.getElementById('hvx-edit-chrome');
    if (!st) {
      st = document.createElement('style');
      st.id = 'hvx-edit-chrome';
      st.textContent = EDIT_CSS;
      (document.head || document.documentElement).appendChild(st);
    }
    ensureRing();
    var wrap = document.getElementById('wrap');
    if (wrap && !wrap.__hvxRingBound) {
      wrap.__hvxRingBound = true;
      wrap.addEventListener('scroll', function () { updateRing(); });
    }
    if (!window.__hvxRingBound) {
      window.__hvxRingBound = true;
      window.addEventListener('resize', function () { updateRing(); });
    }
    updateRing();
    return true;
  }

  /* 离开演示文稿类型时移除编辑视图专用样式（不触碰文档内容）。 */
  function disableEditChrome() {
    var st = document.getElementById('hvx-edit-chrome');
    if (st && st.parentNode) st.parentNode.removeChild(st);
    if (ring) ring.style.opacity = '0';
    return true;
  }

  var ANIM_CSS = '@keyframes hvxFade{from{opacity:0}to{opacity:1}}'
    + '@keyframes hvxSlide{from{opacity:0;transform:translateX(7%)}to{opacity:1;transform:none}}'
    + '@keyframes hvxZoom{from{opacity:0;transform:scale(.88)}to{opacity:1;transform:none}}'
    + '@keyframes hvxMosaic{0%{opacity:.1;filter:blur(10px) contrast(.35)}55%{opacity:.7;filter:blur(3px)}'
    + '100%{opacity:1;filter:none}}'
    + '@keyframes hvxFlip{from{opacity:0;transform:perspective(1000px) rotateY(-22deg)}to{opacity:1;transform:none}}';

  /* 唯一的页数真值：只统计顶层 section.slide。
     嵌套 section.slide（粘贴/插入造成）会被 querySelectorAll 返回两次，
     导致“同一页生成两张缩略图”，这里按祖先过滤掉。 */
  function slides() {
    var all = Array.prototype.slice.call(paper.querySelectorAll('section.slide'));
    return all.filter(function (el) {
      var p = el.parentElement;
      while (p && p !== paper) {
        if (p.tagName === 'SECTION' && p.classList.contains('slide')) return false;
        p = p.parentElement;
      }
      return true;
    });
  }

  function pages() {
    var list = slides();
    return list.length ? list : [paper];
  }

  function titleOf(el) {
    if (el === paper) {
      var t0 = (paper.innerText || '').trim().split('\n')[0];
      return t0 || '（整篇）';
    }
    var h = el.querySelector('h1,h2,h3');
    var t = h ? (h.innerText || '') : (el.innerText || '');
    t = (t || '').trim().split('\n')[0];
    return t || '（空页）';
  }

  function currentIndex() {
    var list = pages();
    var sel = window.getSelection();
    var node = sel && sel.anchorNode ? sel.anchorNode : null;
    if (window.__officeWorkspace && document.documentElement.dataset.officeMode === 'presentation')
      return window.__officeWorkspace.current();
    if (node && list.length) {
      var el = node.nodeType === 1 ? node : node.parentElement;
      while (el && el !== paper) {
        if (el.tagName === 'SECTION' && el.classList.contains('slide')) {
          var idx = list.indexOf(el);
          if (idx >= 0) return idx;
        }
        el = el.parentElement;
      }
    }
    return Math.max(0, Math.min(active, list.length - 1));
  }

  function currentHost() {
    var list = pages();
    return list[Math.max(0, Math.min(currentIndex(), list.length - 1))] || paper;
  }

  function resolveTargets(opts) {
    var all = pages();
    var scope = (opts && opts.scope) || 'current';
    if (scope === 'all') return all;
    if (scope === 'range') {
      var a = Math.max(1, parseInt(opts.start, 10) || 1) - 1;
      var b = Math.max(a + 1, parseInt(opts.end, 10) || (a + 1));
      return all.slice(a, b);
    }
    var i = currentIndex();
    return all.slice(i, i + 1);
  }

  function info() {
    return JSON.stringify(pages().map(function (el, i) {
      return { index: i, title: titleOf(el) };
    }));
  }

  function goto(i, instant) {
    var list = pages();
    if (!list.length) return false;
    i = Math.max(0, Math.min(list.length - 1, parseInt(i, 10) || 0));
    active = i;
    if (window.__officeWorkspace) window.__officeWorkspace.showSlide(i);
    list[i].scrollIntoView({ block: 'center', behavior: instant ? 'auto' : 'smooth' });
    setTimeout(updateRing, instant ? 0 : 320);
    return true;
  }

  /* 缩略图截图专用：把第 i 页对齐到视口顶部；整页高于视口时临时缩小整页，
     保证一次截图就能覆盖整页（不会跨页、不会只截到半页）。 */
  var zoomBase = null;
  function scrollToPage(i) {
    var list = pages();
    if (!list.length) return false;
    i = Math.max(0, Math.min(list.length - 1, parseInt(i, 10) || 0));
    active = i;
    if (window.__officeWorkspace) window.__officeWorkspace.beginCapture(i);
    if (zoomBase === null) zoomBase = paper.style.zoom || '';
    paper.style.zoom = '';
    var el = list[i];
    var wrap = document.getElementById('wrap');
    var vh = (wrap ? wrap.clientHeight : window.innerHeight) - 40;
    var vw = (wrap ? wrap.clientWidth : window.innerWidth) - 64;
    var rect = el.getBoundingClientRect();
    if (vh > 40 && vw > 40) {
      paper.style.zoom = String(Math.max(0.1, Math.min(1, vh / rect.height, vw / rect.width)));
    }
    el.scrollIntoView({ block: 'start', behavior: 'auto' });
    updateRing();
    return true;
  }

  function endCapture() {
    if (window.__officeWorkspace) window.__officeWorkspace.endCapture();
    if (zoomBase !== null) paper.style.zoom = zoomBase;
    zoomBase = null;
  }

  function scrollTop() {
    var w = document.getElementById('wrap');
    return w ? w.scrollTop : (window.scrollY || 0);
  }

  function setScroll(v) {
    var n = parseFloat(v) || 0;
    var w = document.getElementById('wrap');
    if (w) w.scrollTop = n; else window.scrollTo(0, n);
    updateRing();
  }

  /* 第 i 页的视口内矩形（按视口裁剪）+ 视口宽 / 整页宽高。
     宿主用“截图实际像素宽 / vw”反推缩放，保证像素级对齐。 */
  function rectOf(i) {
    var list = pages();
    var el = list[parseInt(i, 10) || 0];
    if (!el) return null;
    var r = el.getBoundingClientRect();
    var vw = window.innerWidth || document.documentElement.clientWidth;
    var vh = window.innerHeight || document.documentElement.clientHeight;
    var x = Math.max(0, r.left);
    var y = Math.max(0, r.top);
    var right = Math.min(vw, r.right);
    var bottom = Math.min(vh, r.bottom);
    return JSON.stringify({
      x: x, y: y,
      w: Math.max(1, right - x),
      h: Math.max(1, bottom - y),
      vw: vw,
      pageW: Math.max(1, r.width),
      pageH: Math.max(1, r.height),
      scale: window.devicePixelRatio || 1
    });
  }

  function cur() {
    var list = pages();
    return Math.max(0, Math.min(currentIndex(), list.length - 1));
  }

  /* 只改“当前页”并刷新高亮环，不滚动（缩略图刷新收尾用）。 */
  function setActive(i) {
    var list = pages();
    active = Math.max(0, Math.min(list.length - 1, parseInt(i, 10) || 0));
    if (window.__officeWorkspace) window.__officeWorkspace.showSlide(active);
    updateRing();
    return active;
  }

  /* 删除第 i 页：返回剩余页数；拒绝删到 0 页（返回 -1）。 */
  function removePage(i) {
    var list = slides();
    if (list.length <= 1) return -1;
    var idx = Math.max(0, Math.min(list.length - 1, parseInt(i, 10) || 0));
    var el = list[idx];
    if (!el || !el.parentNode) return -1;
    el.parentNode.removeChild(el);
    var rest = slides().length;
    if (rest <= 0) return -1;
    active = Math.max(0, Math.min(active, rest - 1));
    updateRing();
    return rest;
  }

  /* ---------- 片段插入（优先进入当前页，避免落在幻灯片之外） ---------- */
  function insertIntoPage(html) {
    var host = currentHost();
    host.insertAdjacentHTML('beforeend', html || '');
    return true;
  }

  /* ---------- 背景 ---------- */
  function applyBackground(opts) {
    var list = resolveTargets(opts || {});
    var mode = opts && opts.mode === 'image' ? 'image' : 'color';
    var value = String((opts && opts.value) || '');
    list.forEach(function (el) {
      if (mode === 'image') {
        el.style.backgroundImage = 'url("' + value.replace(/"/g, '%22') + '")';
        el.style.backgroundSize = 'cover';
        el.style.backgroundPosition = 'center';
        el.style.backgroundRepeat = 'no-repeat';
      } else {
        el.style.background = value;
        el.style.backgroundImage = 'none';
        el.style.backgroundSize = '';
        el.style.backgroundPosition = '';
        el.style.backgroundRepeat = '';
      }
      el.setAttribute('data-hvx-bg', mode);
    });
    return list.length;
  }

  function clearBackground(opts) {
    var list = resolveTargets(opts || {});
    list.forEach(function (el) {
      el.style.background = '';
      el.style.backgroundImage = 'none';
      el.removeAttribute('data-hvx-bg');
    });
    return list.length;
  }

  /* ---------- 翻页动画 ---------- */
  function ensureAnimStyle(host) {
    if (paper.querySelector('#hvx-anim-style')) return;
    var st = document.createElement('style');
    st.id = 'hvx-anim-style';
    st.textContent = ANIM_CSS;
    (host || paper).appendChild(st);
  }

  function setTransition(name, opts) {
    var list = resolveTargets(opts || {});
    if (!list.length) return 0;
    if (name === 'none') {
      list.forEach(function (el) {
        el.style.animation = 'none';
        el.removeAttribute('data-hvx-anim');
      });
      return list.length;
    }
    ensureAnimStyle(list[0]);
    var map = {
      fade: 'hvxFade .6s ease both',
      slide: 'hvxSlide .55s cubic-bezier(.22,.61,.36,1) both',
      mosaic: 'hvxMosaic .75s ease both',
      zoom: 'hvxZoom .55s ease both',
      flip: 'hvxFlip .65s ease both'
    };
    var css = map[name] || map.fade;
    list.forEach(function (el) {
      el.style.animation = 'none';
      void el.offsetWidth;
      el.style.animation = css;
      el.setAttribute('data-hvx-anim', name);
    });
    return list.length;
  }

  /* ---------- 文字格式 ---------- */
  function ensureCaret() {
    try { paper.focus(); } catch (e) { }
    var sel = window.getSelection();
    if (sel && sel.rangeCount > 0) {
      var node = sel.getRangeAt(0).commonAncestorContainer;
      if (node && (node === paper || paper.contains(node))) return;
    }
    var range = document.createRange();
    range.selectNodeContents(paper);
    range.collapse(false);
    if (sel) { sel.removeAllRanges(); sel.addRange(range); }
  }

  function applyFontSize(px) {
    ensureCaret();
    document.execCommand('styleWithCSS', false, false);
    document.execCommand('fontSize', false, '7');
    var fonts = paper.querySelectorAll('font[size="7"]');
    for (var i = 0; i < fonts.length; i++) {
      var el = fonts[i];
      var span = document.createElement('span');
      span.style.fontSize = px + 'px';
      span.innerHTML = el.innerHTML;
      el.parentNode.replaceChild(span, el);
    }
  }

  function applyFontFamily(family) {
    ensureCaret();
    document.execCommand('styleWithCSS', false, false);
    document.execCommand('fontName', false, family);
    var fonts = paper.querySelectorAll('font[face]');
    for (var i = 0; i < fonts.length; i++) {
      var el = fonts[i];
      if (el.getAttribute('data-hvx-face') === '1') continue;
      var span = document.createElement('span');
      span.style.fontFamily = el.getAttribute('face') || family;
      span.setAttribute('data-hvx-face', '1');
      span.innerHTML = el.innerHTML;
      el.parentNode.replaceChild(span, el);
    }
  }

  function applyForeColor(hex) {
    ensureCaret();
    document.execCommand('styleWithCSS', false, true);
    document.execCommand('foreColor', false, hex);
  }

  function cmd(name) {
    ensureCaret();
    document.execCommand(name, false, null);
  }

  /* ---------- 自由文本框 ---------- */
  function addTextBox() {
    var host = currentHost();
    if (getComputedStyle(host).position === 'static') host.style.position = 'relative';

    var box = document.createElement('div');
    box.className = 'hvx-textbox';
    box.setAttribute('contenteditable', 'false');
    box.style.cssText = 'position:absolute;left:24px;top:24px;min-width:170px;min-height:46px;'
      + 'border:1px dashed #00A6C0;background:rgba(255,255,255,.92);border-radius:4px;'
      + 'resize:both;overflow:auto;z-index:20';

    var handle = document.createElement('div');
    handle.className = 'hvx-tb-handle';
    handle.textContent = '⠿ 拖动';
    handle.style.cssText = 'cursor:move;font:11px/18px "Segoe UI","Microsoft YaHei",sans-serif;'
      + 'padding:0 4px;background:#E6F7FB;color:#0B6C7C;border-bottom:1px solid #B7DDE5;user-select:none';

    var body = document.createElement('div');
    body.className = 'hvx-tb-body';
    body.setAttribute('contenteditable', 'true');
    body.style.cssText = 'min-height:26px;padding:4px 6px;font-size:18px;line-height:1.5;outline:none';
    body.textContent = '双击编辑文字';

    box.appendChild(handle);
    box.appendChild(body);
    host.appendChild(box);
    enableDrag(box, handle);

    try {
      body.focus();
      var range = document.createRange();
      range.selectNodeContents(body);
      var sel = window.getSelection();
      sel.removeAllRanges();
      sel.addRange(range);
    } catch (e) { }
    return true;
  }

  function enableDrag(el, handle) {
    handle.addEventListener('pointerdown', function (e) {
      e.preventDefault();
      e.stopPropagation();
      var parent = el.parentElement;
      if (!parent) return;
      var pr = parent.getBoundingClientRect();
      var er = el.getBoundingClientRect();
      var ox = e.clientX - er.left;
      var oy = e.clientY - er.top;
      var scaleX = pr.width / parent.offsetWidth || 1;
      var scaleY = pr.height / parent.offsetHeight || 1;
      function move(ev) {
        el.style.left = Math.max(0, (ev.clientX - pr.left - ox) / scaleX) + 'px';
        el.style.top = Math.max(0, (ev.clientY - pr.top - oy) / scaleY) + 'px';
      }
      function up() {
        document.removeEventListener('pointermove', move);
        document.removeEventListener('pointerup', up);
      }
      document.addEventListener('pointermove', move);
      document.addEventListener('pointerup', up);
    });
  }

  /* ---------- 图形绘制 ---------- */
  var drawCleanup = null;
  var shapeSeq = 0;

  function beginDraw(kind, color) {
    if (drawCleanup) { drawCleanup(); drawCleanup = null; }
    var host = currentHost();
    if (getComputedStyle(host).position === 'static') host.style.position = 'relative';

    var layer = document.createElement('div');
    layer.style.cssText = 'position:fixed;left:0;top:0;right:0;bottom:0;z-index:9990;'
      + 'cursor:crosshair;background:rgba(0,200,224,.04)';
    document.body.appendChild(layer);

    var start = null;
    var shape = null;

    function point(e) {
      var hr = host.getBoundingClientRect();
      return { x: e.clientX - hr.left, y: e.clientY - hr.top };
    }
    function down(e) {
      if (e.button !== 0) return;
      e.preventDefault();
      start = point(e);
      shape = createShape(kind, color);
      host.appendChild(shape);
      updateShape(shape, kind, start, start);
      try { layer.setPointerCapture(e.pointerId); } catch (err) { }
    }
    function move(e) {
      if (!start || !shape) return;
      updateShape(shape, kind, start, point(e));
    }
    function up(e) {
      if (shape && start) updateShape(shape, kind, start, point(e));
      cleanup();
    }
    function onKey(e) {
      if (e.key !== 'Escape') return;
      if (shape && shape.parentNode) shape.parentNode.removeChild(shape);
      cleanup();
    }
    function cleanup() {
      document.removeEventListener('keydown', onKey, true);
      if (layer.parentNode) layer.parentNode.removeChild(layer);
      start = null;
      shape = null;
      drawCleanup = null;
    }

    layer.addEventListener('pointerdown', down);
    layer.addEventListener('pointermove', move);
    layer.addEventListener('pointerup', up);
    document.addEventListener('keydown', onKey, true);
    drawCleanup = cleanup;
    return true;
  }

  function createShape(kind, color) {
    var el;
    if (kind === 'line' || kind === 'arrow') {
      var id = 'hvx-a-' + (++shapeSeq);
      var ns = 'http://www.w3.org/2000/svg';
      el = document.createElementNS(ns, 'svg');
      el.setAttribute('viewBox', '0 0 100 100');
      el.setAttribute('preserveAspectRatio', 'none');
      el.style.cssText = 'position:absolute;left:0;top:0;width:1px;height:1px;'
        + 'overflow:visible;z-index:21';
      var marker = kind === 'arrow'
        ? '<defs><marker id="' + id + '" markerWidth="6" markerHeight="6" refX="5" refY="3" orient="auto">'
          + '<path d="M0,0 L6,3 L0,6 z" fill="' + color + '"/></marker></defs>'
        : '';
      el.innerHTML = marker + '<line x1="0" y1="0" x2="100" y2="100" stroke="' + color + '"'
        + ' stroke-width="2" vector-effect="non-scaling-stroke"'
        + (kind === 'arrow' ? ' marker-end="url(#' + id + ')"' : '')
        + '/>';
    } else {
      el = document.createElement('div');
      var radius = kind === 'ellipse' ? '50%' : (kind === 'round' ? '10px' : '2px');
      el.style.cssText = 'position:absolute;left:0;top:0;width:1px;height:1px;box-sizing:border-box;'
        + 'border:2px solid ' + color + ';background:' + hexToRgba(color, 0.15) + ';'
        + 'border-radius:' + radius + ';z-index:21';
    }
    return el;
  }

  function updateShape(el, kind, a, b) {
    var x = Math.min(a.x, b.x);
    var y = Math.min(a.y, b.y);
    var w = Math.max(2, Math.abs(b.x - a.x));
    var h = Math.max(2, Math.abs(b.y - a.y));
    el.style.left = x + 'px';
    el.style.top = y + 'px';
    el.style.width = w + 'px';
    el.style.height = h + 'px';
    if (kind === 'line' || kind === 'arrow') {
      var line = el.querySelector('line');
      if (line) {
        var x1 = a.x <= b.x ? 0 : 100;
        var y1 = a.y <= b.y ? 0 : 100;
        line.setAttribute('x1', String(x1));
        line.setAttribute('y1', String(y1));
        line.setAttribute('x2', String(100 - x1));
        line.setAttribute('y2', String(100 - y1));
      }
    }
  }

  function hexToRgba(hex, alpha) {
    var s = String(hex || '').replace('#', '');
    if (s.length === 3) s = s[0] + s[0] + s[1] + s[1] + s[2] + s[2];
    if (s.length !== 6) return 'rgba(0,200,224,' + alpha + ')';
    var r = parseInt(s.substring(0, 2), 16);
    var g = parseInt(s.substring(2, 4), 16);
    var b = parseInt(s.substring(4, 6), 16);
    return 'rgba(' + r + ',' + g + ',' + b + ',' + alpha + ')';
  }

  /* ---------- 取色器（点击页面元素取材） ---------- */
  var sampling = false;

  function beginSampleColor() {
    if (sampling) return true;
    sampling = true;
    document.body.style.cursor = 'crosshair';

    function toHex(rgb) {
      var m = String(rgb).match(/rgba?\(([^)]+)\)/);
      if (!m) return String(rgb || '');
      var p = m[1].split(',').map(function (v) { return parseFloat(v); });
      function h(n) {
        n = Math.round(n);
        var s = n.toString(16);
        return s.length === 1 ? '0' + s : s;
      }
      return '#' + h(p[0]) + h(p[1]) + h(p[2]);
    }

    function done(color) {
      sampling = false;
      document.body.style.cursor = '';
      document.removeEventListener('click', onClick, true);
      document.removeEventListener('keydown', onKey, true);
      try {
        if (window.chrome && window.chrome.webview) {
          window.chrome.webview.postMessage({ type: 'pptx-color', color: color });
        }
      } catch (e) { }
    }

    function onClick(e) {
      e.preventDefault();
      e.stopPropagation();
      var el = e.target;
      var color = '';
      while (el && el !== document.documentElement) {
        var bg = window.getComputedStyle(el).backgroundColor;
        if (bg && bg !== 'transparent' && bg !== 'rgba(0, 0, 0, 0)') { color = bg; break; }
        el = el.parentElement;
      }
      if (!color) {
        color = window.getComputedStyle(paper).backgroundColor || '#FFFFFF';
      }
      done(toHex(color));
    }

    function onKey(e) {
      if (e.key === 'Escape') done('');
    }

    document.addEventListener('click', onClick, true);
    document.addEventListener('keydown', onKey, true);
    return true;
  }

  ensureEditChrome();

  window.__hvx = {
    version: 3,
    info: info,
    goto: goto,
    rectOf: rectOf,
    scrollTop: scrollTop,
    setScroll: setScroll,
    scrollToPage: scrollToPage,
    endCapture: endCapture,
    removePage: removePage,
    cur: cur,
    setActive: setActive,
    ring: updateRing,
    ensureEditChrome: ensureEditChrome,
    disableEditChrome: disableEditChrome,
    setImmersiveKeys: setImmersiveKeys,
    insertIntoPage: insertIntoPage,
    setBackground: applyBackground,
    clearBackground: clearBackground,
    setTransition: setTransition,
    applyFontSize: applyFontSize,
    applyFontFamily: applyFontFamily,
    applyForeColor: applyForeColor,
    cmd: cmd,
    addTextBox: addTextBox,
    beginDraw: beginDraw,
    beginSampleColor: beginSampleColor,
    count: function () { return pages().length; }
  };
})();
""";

    // ==================== 内置 JS 演示程序（iframe srcdoc） ====================

    private const string CanvasDemoDoc = """
<!DOCTYPE html>
<html><head><meta charset="utf-8"/>
<style>html,body{margin:0;height:100%;overflow:hidden;background:#0A0F14}canvas{display:block}</style>
</head><body><canvas id="c"></canvas>
<script>
var c=document.getElementById('c'),g=c.getContext('2d'),ps=[];
function fit(){c.width=c.clientWidth||800;c.height=c.clientHeight||360;}
fit();window.addEventListener('resize',fit);
for(var i=0;i<80;i++){ps.push({x:Math.random()*c.width,y:Math.random()*c.height,vx:(Math.random()-.5)*.7,vy:(Math.random()-.5)*.7,r:Math.random()*2+1});}
function loop(){g.clearRect(0,0,c.width,c.height);for(var i=0;i<ps.length;i++){var p=ps[i];p.x+=p.vx;p.y+=p.vy;if(p.x<0||p.x>c.width)p.vx*=-1;if(p.y<0||p.y>c.height)p.vy*=-1;g.beginPath();g.arc(p.x,p.y,p.r,0,Math.PI*2);g.fillStyle='#00C8E0';g.fill();}requestAnimationFrame(loop);}
loop();
</script></body></html>
""";

    private const string AnimeDemoDoc = """
<!DOCTYPE html>
<html><head><meta charset="utf-8"/>
<style>html,body{margin:0;height:100%;overflow:hidden;background:#0A0F14;display:flex;align-items:center;justify-content:center}#b{width:64px;height:64px;border-radius:12px;background:#00C8E0}</style>
<script src="https://cdn.jsdelivr.net/npm/animejs@3.2.2/lib/anime.min.js"></script>
</head><body><div id="b"></div>
<script>
if(window.anime){anime({targets:'#b',translateX:[-140,140],rotate:[0,360],duration:2200,loop:true,direction:'alternate',easing:'easeInOutQuad'});}
</script></body></html>
""";

    private const string P5DemoDoc = """
<!DOCTYPE html>
<html><head><meta charset="utf-8"/>
<style>html,body{margin:0;height:100%;overflow:hidden}</style>
<script src="https://cdn.jsdelivr.net/npm/p5@1.9.4/lib/p5.min.js"></script>
</head><body>
<script>
function setup(){createCanvas(windowWidth,windowHeight);}
function draw(){background(10,15,20);noStroke();fill(0,200,224);var t=millis()/900;ellipse(width/2+cos(t)*80,height/2+sin(t)*60,64,64);}
</script></body></html>
""";

    // ==================== 悬浮功能面板 + 可拖动悬浮球 ====================

    private const double OpsFabSize = 52;
    private const double OpsFabMinEdge = 8;
    private const double OpsPanelGap = 10;
    private bool _opsPanelOpen;
    private bool _opsFabWired;
    private bool _opsFabDragging;
    private bool _opsFabMoved;
    private uint _opsFabPointer;
    private Windows.Foundation.Point _opsFabStartPoint;
    private double _opsFabStartLeft;
    private double _opsFabStartTop;
    private bool _selectionUpdating;

    private static readonly string OpsFabPosPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AI-Tool-Box", "editor_ops_fab_pos.json");

    private void WireOpsFab()
    {
        if (_opsFabWired) return;
        _opsFabWired = true;
        OpsFab.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnOpsFabPointerPressed), true);
        OpsFab.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnOpsFabPointerMoved), true);
        OpsFab.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnOpsFabPointerReleased), true);
        OpsFab.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnOpsFabPointerCaptureLost), true);
        OpsFab.Click += OnOpsFabClick;
        OpsOverlayCanvas.SizeChanged += (_, _) =>
        {
            // 窗口尺寸变化时把悬浮球拉回可视区域。
            var left = Canvas.GetLeft(OpsFab);
            var top = Canvas.GetTop(OpsFab);
            if (!double.IsNaN(left) && !double.IsNaN(top)) SetOpsFabPosition(left, top);
            if (_opsPanelOpen) UpdateOpsPanelLayout();
        };
        EnsureOpsFabPosition();
    }

    private void EnsureOpsFabPosition()
    {
        if (TryLoadOpsFabPosition(out var left, out var top)) SetOpsFabPosition(left, top);
        else SetOpsFabPosition(RootGrid.ActualWidth - OpsFabSize - 20, RootGrid.ActualHeight - OpsFabSize - 20);
        OpsFab.Opacity = 1;
    }

    private void SetOpsFabPosition(double left, double top)
    {
        var w = OpsOverlayCanvas.ActualWidth > 1 ? OpsOverlayCanvas.ActualWidth : RootGrid.ActualWidth;
        var h = OpsOverlayCanvas.ActualHeight > 1 ? OpsOverlayCanvas.ActualHeight : RootGrid.ActualHeight;
        var maxLeft = Math.Max(OpsFabMinEdge, w - OpsFabSize - OpsFabMinEdge);
        var maxTop = Math.Max(OpsFabMinEdge, h - OpsFabSize - OpsFabMinEdge);
        Canvas.SetLeft(OpsFab, Math.Clamp(left, OpsFabMinEdge, maxLeft));
        Canvas.SetTop(OpsFab, Math.Clamp(top, OpsFabMinEdge, maxTop));
    }

    private void OnOpsFabPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(OpsFab);
        if (!point.Properties.IsLeftButtonPressed) return;
        _opsFabDragging = true;
        _opsFabMoved = false;
        _opsFabPointer = e.Pointer.PointerId;
        _opsFabStartPoint = point.Position;
        _opsFabStartLeft = Canvas.GetLeft(OpsFab);
        _opsFabStartTop = Canvas.GetTop(OpsFab);
        if (double.IsNaN(_opsFabStartLeft)) _opsFabStartLeft = 0;
        if (double.IsNaN(_opsFabStartTop)) _opsFabStartTop = 0;
        OpsFab.CapturePointer(e.Pointer);
    }

    private void OnOpsFabPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_opsFabDragging || e.Pointer.PointerId != _opsFabPointer) return;
        var p = e.GetCurrentPoint(OpsFab).Position;
        var dx = p.X - _opsFabStartPoint.X;
        var dy = p.Y - _opsFabStartPoint.Y;
        if (!_opsFabMoved && (Math.Abs(dx) > 4 || Math.Abs(dy) > 4)) _opsFabMoved = true;
        if (!_opsFabMoved) return;
        SetOpsFabPosition(_opsFabStartLeft + dx, _opsFabStartTop + dy);
        if (_opsPanelOpen) UpdateOpsPanelLayout();
    }

    private void OnOpsFabPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_opsFabDragging) return;
        _opsFabDragging = false;
        OpsFab.ReleasePointerCapture(e.Pointer);
        SaveOpsFabPosition();
        if (_opsPanelOpen) UpdateOpsPanelLayout();
    }

    private void OnOpsFabPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _opsFabDragging = false;
        SaveOpsFabPosition();
    }

    private void OnOpsFabClick(object sender, RoutedEventArgs e)
    {
        if (_opsFabMoved) { _opsFabMoved = false; return; }
        ToggleOpsPanel();
    }

    private void OnToggleOpsPanelClick(object sender, RoutedEventArgs e) => ToggleOpsPanel();

    private void OnCloseOpsPanelClick(object sender, RoutedEventArgs e) => CloseOpsPanel();

    private void ToggleOpsPanel()
    {
        if (_opsPanelOpen) CloseOpsPanel();
        else OpenOpsPanel();
    }

    private void OpenOpsPanel()
    {
        _opsPanelOpen = true;
        OpsFloatPanel.Visibility = Visibility.Visible;
        UpdateOpsPanelLayout();
    }

    private void CloseOpsPanel()
    {
        _opsPanelOpen = false;
        OpsFloatPanel.Visibility = Visibility.Collapsed;
    }

    /// <summary>面板贴靠悬浮球，优先放在球左侧，空间不足时放右侧，并整体夹在窗口内。</summary>
    private void UpdateOpsPanelLayout()
    {
        var w = OpsOverlayCanvas.ActualWidth > 1 ? OpsOverlayCanvas.ActualWidth : RootGrid.ActualWidth;
        var h = OpsOverlayCanvas.ActualHeight > 1 ? OpsOverlayCanvas.ActualHeight : RootGrid.ActualHeight;
        OpsFloatPanel.Width = Math.Min(340, Math.Max(240, w - 24));
        OpsFloatPanel.MaxHeight = Math.Max(220, h - 24);
        OpsFloatPanel.UpdateLayout();

        var fabLeft = Canvas.GetLeft(OpsFab);
        var fabTop = Canvas.GetTop(OpsFab);
        if (double.IsNaN(fabLeft)) fabLeft = w - OpsFabSize - 20;
        if (double.IsNaN(fabTop)) fabTop = h - OpsFabSize - 20;

        var panelW = OpsFloatPanel.ActualWidth > 1 ? OpsFloatPanel.ActualWidth : OpsFloatPanel.Width;
        var panelH = OpsFloatPanel.ActualHeight > 1 ? OpsFloatPanel.ActualHeight : 380;

        var left = fabLeft - panelW - OpsPanelGap;
        if (left < 8) left = Math.Min(fabLeft + OpsFabSize + OpsPanelGap, Math.Max(8, w - panelW - 8));
        var top = fabTop + OpsFabSize - panelH;
        top = Math.Clamp(top, 8, Math.Max(8, h - panelH - 8));

        Canvas.SetLeft(OpsFloatPanel, Math.Clamp(left, 0, Math.Max(0, w - panelW)));
        Canvas.SetTop(OpsFloatPanel, top);
    }

    private sealed class OpsFabPositionState
    {
        public double Left { get; set; }
        public double Top { get; set; }
    }

    private static bool TryLoadOpsFabPosition(out double left, out double top)
    {
        left = 0;
        top = 0;
        try
        {
            if (!File.Exists(OpsFabPosPath)) return false;
            var state = JsonSerializer.Deserialize<OpsFabPositionState>(File.ReadAllText(OpsFabPosPath));
            if (state is null) return false;
            left = state.Left;
            top = state.Top;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void SaveOpsFabPosition()
    {
        try
        {
            var dir = Path.GetDirectoryName(OpsFabPosPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var state = new OpsFabPositionState
            {
                Left = Canvas.GetLeft(OpsFab),
                Top = Canvas.GetTop(OpsFab)
            };
            File.WriteAllText(OpsFabPosPath, JsonSerializer.Serialize(state));
        }
        catch
        {
            // 位置持久化失败不影响编辑。
        }
    }

    // ==================== 内置版式 / 形状库 / 图标库 ====================

    private async void OnSlideTemplateClick(object sender, RoutedEventArgs e)
    {
        var tag = (sender as FrameworkElement)?.Tag as string ?? "cover";
        var scheme = (TemplateSchemeBox.SelectedValue as string) ?? "light";
        if (!await TryInjectPptxHelperAsync()) return;
        try
        {
            var js = $"window.__hv && window.__hv.insertSlideTemplate({JsonSerializer.Serialize(tag)}, "
                + $"{JsonSerializer.Serialize(scheme)})";
            await RunScriptAsync(js);
            StatusText.Text = "已按内置版式插入新幻灯片。";
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "插入版式模板失败");
            StatusText.Text = $"插入版式失败：{ex.Message}";
        }
    }

    private async void OnShapeLibraryClick(object sender, RoutedEventArgs e)
    {
        var name = (sender as FrameworkElement)?.Tag as string ?? "rect";
        var color = (ShapeColorBox.SelectedValue as string) ?? "#2E86DE";
        try
        {
            await RunScriptAsync(
                $"window.__hv && window.__hv.insertLibraryShape({JsonSerializer.Serialize(name)}, "
                + $"{JsonSerializer.Serialize(color)})");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "插入形状失败");
        }
    }

    private async void OnIconLibraryClick(object sender, RoutedEventArgs e)
    {
        var glyph = (sender as FrameworkElement)?.Tag as string ?? "★";
        var color = (ShapeColorBox.SelectedValue as string) ?? "#2E86DE";
        try
        {
            await RunScriptAsync(
                $"window.__hv && window.__hv.insertLibraryIcon({JsonSerializer.Serialize(glyph)}, "
                + $"{JsonSerializer.Serialize(color)})");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "插入图标失败");
        }
    }

    // ==================== 右侧属性面板：动态选区 ====================

    private async void OnObjectGeometryChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_selectionUpdating) return;
        var x = double.IsNaN(ObjXBox.Value) ? 0 : ObjXBox.Value;
        var y = double.IsNaN(ObjYBox.Value) ? 0 : ObjYBox.Value;
        var w = double.IsNaN(ObjWBox.Value) ? 0 : ObjWBox.Value;
        var h = double.IsNaN(ObjHBox.Value) ? 0 : ObjHBox.Value;
        var payload = JsonSerializer.Serialize(new { x, y, w, h });
        try
        {
            await RunScriptAsync($"window.__hv && window.__hv.setSelectionBox({payload})");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "设置对象位置失败");
        }
    }

    private async void OnObjectOrderClick(object sender, RoutedEventArgs e)
    {
        var mode = (sender as FrameworkElement)?.Tag as string == "front" ? "front" : "back";
        try
        {
            await RunScriptAsync($"window.__hv && window.__hv.zOrder({JsonSerializer.Serialize(mode)})");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "调整层级失败");
        }
    }

    private async void OnObjectDuplicateClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await RunScriptAsync("window.__hv && window.__hv.duplicateSelection()");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "复制对象失败");
        }
    }

    private async void OnObjectDeleteClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await RunScriptAsync("window.__hv && window.__hv.deleteSelection()");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "删除对象失败");
        }
    }

    // ==================== 对齐 / 分布 / 形状样式 ====================

    private async void OnAlignClick(object sender, RoutedEventArgs e)
    {
        var mode = (sender as FrameworkElement)?.Tag as string ?? "left";
        try
        {
            await RunScriptAsync($"window.__hv && window.__hv.alignSelection({JsonSerializer.Serialize(mode)})");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "对齐对象失败");
        }
    }

    private async void OnDistributeClick(object sender, RoutedEventArgs e)
    {
        var axis = (sender as FrameworkElement)?.Tag as string == "v" ? "v" : "h";
        try
        {
            await RunScriptAsync($"window.__hv && window.__hv.distributeSelection({JsonSerializer.Serialize(axis)})");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "分布对象失败");
        }
    }

    private async void OnShapeStyleComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_selectionUpdating) return;
        await ApplyShapeStyleAsync();
    }

    private async void OnShapeStyleWidthChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_selectionUpdating) return;
        await ApplyShapeStyleAsync();
    }

    private async Task ApplyShapeStyleAsync()
    {
        var fill = ShapeFillBox.SelectedValue as string ?? "none";
        var stroke = ShapeStrokeBox.SelectedValue as string ?? "none";
        var width = double.IsNaN(ShapeStrokeWidthBox.Value) ? 0 : ShapeStrokeWidthBox.Value;
        try
        {
            var js = $"window.__hv && window.__hv.setShapeStyle({JsonSerializer.Serialize(fill)}, "
                + $"{JsonSerializer.Serialize(stroke)}, {width.ToString(CultureInfo.InvariantCulture)})";
            await RunScriptAsync(js);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "修改形状样式失败");
        }
    }

    // ==================== 一键美化 ====================

    private async void OnBeautifyClick(object sender, RoutedEventArgs e)
    {
        if (!await TryInjectPptxHelperAsync()) return;
        try
        {
            await RunScriptAsync("window.__hv && window.__hv.beautify()");
            StatusText.Text = "已一键美化：标题字号、段落间距与对象网格已统一。";
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "一键美化失败");
            StatusText.Text = $"一键美化失败：{ex.Message}";
        }
    }

    /// <summary>把画布回传的选区类型映射到属性面板：显示对象位置区块 / 文字格式标题 / 提示语。</summary>
    internal void ApplySelectionToPropertyPane(JsonElement root)
    {
        var kind = root.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String
            ? (k.GetString() ?? "none")
            : "none";

        SelectionKindText.Text = kind switch
        {
            "image" => "图片",
            "shape" => "图形 / 形状",
            "chart" => "图表",
            "table" => "表格",
            "media" => "媒体（视频 / 网页）",
            "text" => "文本框 / 文字块",
            "slide" => "整页幻灯片",
            "multi" => "多项对象",
            _ => "未选中对象",
        };

        var isObject = kind is "image" or "shape" or "chart" or "table" or "media" or "text" or "multi";
        ObjectPanel.Visibility = isObject ? Visibility.Visible : Visibility.Collapsed;

        var isShape = kind == "shape" && root.TryGetProperty("shape", out _);
        ShapeStylePanel.Visibility = isShape ? Visibility.Visible : Visibility.Collapsed;

        SelectionHintText.Text = kind switch
        {
            "slide" => "整页选中：可设置背景、复制或删除整页。",
            "multi" => "多选：可用 Delete 删除、Ctrl+D 复制。",
            "none" => "在画布中点选对象或文字，这里显示可调整的属性。",
            _ => "可拖动对象边缘缩放；方向键微调 1px（Shift 10px）。",
        };

        TextFormatTitle.Text = kind is "text" or "table"
            ? "文字格式（选中文字后可用）"
            : "文字格式（先在画布中选中文字）";

        if (!isObject)
        {
            return;
        }

        _selectionUpdating = true;
        try
        {
            if (root.TryGetProperty("x", out var xEl) && xEl.ValueKind == JsonValueKind.Number)
                ObjXBox.Value = xEl.GetDouble();
            if (root.TryGetProperty("y", out var yEl) && yEl.ValueKind == JsonValueKind.Number)
                ObjYBox.Value = yEl.GetDouble();
            if (root.TryGetProperty("w", out var wEl) && wEl.ValueKind == JsonValueKind.Number)
                ObjWBox.Value = wEl.GetDouble();
            if (root.TryGetProperty("h", out var hEl) && hEl.ValueKind == JsonValueKind.Number)
                ObjHBox.Value = hEl.GetDouble();

            if (isShape)
            {
                SelectComboByTag(ShapeFillBox,
                    root.TryGetProperty("fill", out var fillEl) ? (fillEl.GetString() ?? "") : "");
                SelectComboByTag(ShapeStrokeBox,
                    root.TryGetProperty("stroke", out var strokeEl) ? (strokeEl.GetString() ?? "") : "");
                if (root.TryGetProperty("strokeWidth", out var swEl) && swEl.ValueKind == JsonValueKind.Number)
                    ShapeStrokeWidthBox.Value = swEl.GetDouble();
            }
        }
        finally
        {
            _selectionUpdating = false;
        }
    }

    private static void SelectComboByTag(ComboBox box, string? tag)
    {
        var target = string.IsNullOrWhiteSpace(tag) ? "none" : tag;
        foreach (var item in box.Items)
        {
            if (item is ComboBoxItem { Tag: string itemTag }
                && string.Equals(itemTag, target, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedItem = item;
                return;
            }
        }
        box.SelectedIndex = 0;
    }
}
