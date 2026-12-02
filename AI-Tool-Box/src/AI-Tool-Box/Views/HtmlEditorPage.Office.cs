using AI_Tool_Box.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Globalization;
using System.Text.Json;

namespace AI_Tool_Box.Views;

/// <summary>办公模式、纸张设置与逐页导航，主界面仍使用原生 WinUI 控件。</summary>
public sealed partial class HtmlEditorPage
{
    private bool _officeModeSync;
    private int _documentPageCount = 1;

    private void SyncOfficeWorkspaceUi()
    {
        _officeModeSync = true;
        EditorModeBox.SelectedIndex = (int)_kind;
        _officeModeSync = false;
        EditorModeTitle.Text = _kind switch
        {
            HtmlProjectKind.Presentation => "演示编辑器 · 12.01",
            HtmlProjectKind.Document => "文档编辑器 · 12.01",
            _ => "表格编辑器 · 12.01"
        };
        PreviousSlideButton.Visibility = Vis(_kind == HtmlProjectKind.Presentation);
        NextSlideButton.Visibility = Vis(_kind == HtmlProjectKind.Presentation);
        if (_kind == HtmlProjectKind.Document) PageInfoText.Text = $"文档 · {_documentPageCount} 页";
        if (_kind == HtmlProjectKind.Spreadsheet) PageInfoText.Text = "电子表格";
    }

    private void OnEditorModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady || _officeModeSync || EditorModeBox.SelectedIndex < 0) return;
        KindChoices.SelectedIndex = EditorModeBox.SelectedIndex;
    }

    private async void OnOfficePageSettingsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_kind == HtmlProjectKind.Spreadsheet)
            {
                StatusText.Text = "电子表格使用无限网格；文档纸张与幻灯片尺寸请先切换对应类型。";
                return;
            }
            var presentation = _kind == HtmlProjectKind.Presentation;
            var choices = new ComboBox { Header = presentation ? "幻灯片比例" : "纸张", HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var item in presentation ? new[] { "宽屏 16:9（960 × 540）", "标准 4:3（960 × 720）", "竖屏 9:16（540 × 960）" }
                         : new[] { "A4 纵向（210 × 297 mm）", "A4 横向（297 × 210 mm）", "Letter（216 × 279 mm）" }) choices.Items.Add(item);
            choices.SelectedIndex = 0;
            var margin = new NumberBox { Header = "四边页边距（mm）", Minimum = 5, Maximum = 50, Value = 20,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, Visibility = Vis(!presentation) };
            if (!presentation && Editor.CoreWebView2 is { } core)
            {
                var raw = await core.ExecuteScriptAsync("window.__officeWorkspace.documentSettings()");
                using var json = JsonDocument.Parse(raw);
                var width = json.RootElement.GetProperty("width").GetDouble();
                var height = json.RootElement.GetProperty("height").GetDouble();
                choices.SelectedIndex = width > height ? 1 : width > 214 ? 2 : 0;
                margin.Value = json.RootElement.GetProperty("margin").GetDouble();
            }
            var content = new StackPanel { Spacing = 12 };
            content.Children.Add(choices);
            content.Children.Add(margin);
            content.Children.Add(new TextBlock { Text = presentation ? "更改画布尺寸不会自动拉伸对象；请按新比例调整对象位置。"
                : "自动分页保持段落/表格完整；单个超高对象会标记溢出，请缩小图片或拆分内容。", TextWrapping = TextWrapping.Wrap });
            var dialog = new ContentDialog { Title = "页面设置", Content = content, PrimaryButtonText = "应用", CloseButtonText = "取消", XamlRoot = XamlRoot };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            if (presentation)
            {
                var size = choices.SelectedIndex switch { 1 => (960, 720), 2 => (540, 960), _ => (960, 540) };
                await RunScriptAsync($"window.__officeWorkspace.setSlideSize({size.Item1},{size.Item2});");
                await RefreshSlideThumbsAsync();
            }
            else
            {
                var size = choices.SelectedIndex switch { 1 => (297, 210), 2 => (216, 279), _ => (210, 297) };
                var value = double.IsFinite(margin.Value) ? Math.Clamp(margin.Value, 5, 50) : 20;
                await RunScriptAsync($"window.__officeWorkspace.setDocumentPage({size.Item1},{size.Item2},{value.ToString(CultureInfo.InvariantCulture)});");
            }
            RequestRefit();
            StatusText.Text = "页面设置已应用，保存后随文档恢复。";
        }
        catch (Exception ex) { _logger.Error(ex, "设置办公页面失败"); StatusText.Text = $"页面设置失败：{ex.Message}"; }
    }

    private async void OnInsertOfficePageBreakClick(object sender, RoutedEventArgs e)
    {
        await InsertSnippetAsync("<hr class=\"page-break\"><p><br></p>");
        await RunScriptAsync("window.__officeWorkspace.paginate();");
    }

    private async void OnRepaginateDocumentClick(object sender, RoutedEventArgs e)
    {
        await RunScriptAsync("window.__officeWorkspace.paginate();");
        RequestRefit();
    }

    private void OnPreviousOfficeSlideClick(object sender, RoutedEventArgs e) => NavigateOfficeSlide(-1);
    private void OnNextOfficeSlideClick(object sender, RoutedEventArgs e) => NavigateOfficeSlide(1);
    private async void NavigateOfficeSlide(int delta)
    {
        if (_kind != HtmlProjectKind.Presentation) return;
        try
        {
            if (!await TryInjectPptxHelperAsync()) return;
            await RunScriptAsync($"window.__hvx.goto({Math.Max(0, _pptxActiveIndex + delta)}, true);");
            RequestRefit();
        }
        catch (Exception ex) { _logger.Warning(ex, "幻灯片翻页失败"); StatusText.Text = ex.Message; }
    }

    private void OnOfficePageMessage(JsonElement message)
    {
        if (!message.TryGetProperty("mode", out var mode)) return;
        if (mode.GetString() == "presentation" && _kind == HtmlProjectKind.Presentation)
        {
            _pptxActiveIndex = message.GetProperty("index").GetInt32();
            var count = message.GetProperty("count").GetInt32();
            UpdateThumbHighlight();
            PageInfoText.Text = $"第 {_pptxActiveIndex + 1} / {Math.Max(1, count)} 页";
        }
        else if (mode.GetString() == "document" && _kind == HtmlProjectKind.Document)
        {
            _documentPageCount = message.GetProperty("count").GetInt32();
            PageInfoText.Text = $"文档 · {_documentPageCount} 页";
            if (message.TryGetProperty("overflow", out var overflow) && overflow.GetBoolean())
                StatusText.Text = "橙框页含超高对象：请缩小图片或拆分长段落/表格，避免导出后换页位置不同。";
        }
    }
}
