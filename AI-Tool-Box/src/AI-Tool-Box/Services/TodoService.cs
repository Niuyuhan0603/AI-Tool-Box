using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Serilog;

namespace AI_Tool_Box.Services;

/// <summary>单条待办：设定时间到点后弹窗提醒；可选按次数与间隔重复延时提醒。</summary>
public sealed class TodoItem : INotifyPropertyChanged
{
    private string _title = string.Empty;
    private DateTime _dueAt;
    private bool _repeatEnabled;
    private int _repeatCount = 3;
    private int _repeatDelayMinutes = 5;
    private int _remindedTimes;
    private DateTime? _nextRemindAt;
    private bool _done;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>提示词 / 待办内容。</summary>
    public string Title
    {
        get => _title;
        set { if (_title != value) { _title = value; OnPropertyChanged(); } }
    }

    /// <summary>首次提醒时间（本地时间）。</summary>
    public DateTime DueAt
    {
        get => _dueAt;
        set { if (_dueAt != value) { _dueAt = value; OnPropertyChanged(); OnPropertyChanged(nameof(StatusText)); OnPropertyChanged(nameof(DueText)); } }
    }

    /// <summary>设定时间显示文案。</summary>
    public string DueText => $"设定时间：{DueAt:yyyy-MM-dd HH:mm}";

    /// <summary>是否启用延时重复提醒。</summary>
    public bool RepeatEnabled
    {
        get => _repeatEnabled;
        set { if (_repeatEnabled != value) { _repeatEnabled = value; OnPropertyChanged(); } }
    }

    /// <summary>延时提醒次数（首次提醒之后额外提醒的次数）。</summary>
    public int RepeatCount
    {
        get => _repeatCount;
        set { if (_repeatCount != value) { _repeatCount = Math.Clamp(value, 0, 99); OnPropertyChanged(); } }
    }

    /// <summary>每次延时提醒的间隔分钟数。</summary>
    public int RepeatDelayMinutes
    {
        get => _repeatDelayMinutes;
        set { if (_repeatDelayMinutes != value) { _repeatDelayMinutes = Math.Clamp(value, 1, 1440); OnPropertyChanged(); } }
    }

    /// <summary>已提醒次数（含首次）。</summary>
    public int RemindedTimes
    {
        get => _remindedTimes;
        set { if (_remindedTimes != value) { _remindedTimes = value; OnPropertyChanged(); } }
    }

    /// <summary>下一次延时提醒时间；为空表示按 DueAt 首次提醒或已结束。</summary>
    public DateTime? NextRemindAt
    {
        get => _nextRemindAt;
        set { if (_nextRemindAt != value) { _nextRemindAt = value; OnPropertyChanged(); OnPropertyChanged(nameof(StatusText)); } }
    }

    /// <summary>已完成 / 已提醒结束。</summary>
    public bool Done
    {
        get => _done;
        set { if (_done != value) { _done = value; OnPropertyChanged(); OnPropertyChanged(nameof(StatusText)); } }
    }

    /// <summary>列表状态文案。</summary>
    public string StatusText
    {
        get
        {
            if (Done) return "已完成";
            if (NextRemindAt is DateTime next) return $"下次提示 {next:MM-dd HH:mm}（第 {RemindedTimes + 1} 次）";
            return $"等待提醒 {DueAt:MM-dd HH:mm}";
        }
    }

    /// <summary>刷新状态显示（延时/完成变更后调用）。</summary>
    public void NotifyStatus() => OnPropertyChanged(nameof(StatusText));

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>待办任务服务：JSON 持久化 + 10 秒轮询调度；到点通过 <see cref="ReminderDue"/> 通知界面弹窗。</summary>
public sealed class TodoService
{
    private static readonly string StoreDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AI-Tool-Box");
    private static readonly string StorePath = Path.Combine(StoreDir, "todos.json");

    private readonly ILogger _logger;
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _timer;
    private readonly object _gate = new();

    /// <summary>到点提醒（UI 线程触发，订阅方负责弹出右下角提醒窗口）。</summary>
    public event EventHandler<TodoItem>? ReminderDue;
    /// <summary>列表内容或状态变更。</summary>
    public event EventHandler? Changed;

    /// <summary>界面绑定的待办集合。</summary>
    public ObservableCollection<TodoItem> Items { get; } = new();

    public TodoService(ILogger logger, DispatcherQueue dispatcher)
    {
        _logger = logger;
        _dispatcher = dispatcher;
        Load();
        _timer = dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(10);
        _timer.IsRepeating = true;
        _timer.Tick += (_, _) => CheckDue();
    }

    /// <summary>启动调度（应用启动时调用一次，幂等）。</summary>
    public void Start()
    {
        if (!_timer.IsRunning) _timer.Start();
    }

    /// <summary>停止调度（应用退出时调用，避免关闭过程中再弹出提醒窗口）。</summary>
    public void Stop()
    {
        try
        {
            if (_timer.IsRunning) _timer.Stop();
        }
        catch
        {
            // 退出阶段 DispatcherQueue 可能已关闭，忽略。
        }
    }

    /// <summary>新增待办并返回。</summary>
    public TodoItem Add(string title, DateTime dueAt, bool repeat, int repeatCount, int repeatDelayMinutes)
    {
        var item = new TodoItem
        {
            Title = string.IsNullOrWhiteSpace(title) ? "待办提醒" : title.Trim(),
            DueAt = dueAt,
            RepeatEnabled = repeat,
            RepeatCount = Math.Max(0, repeatCount),
            RepeatDelayMinutes = Math.Clamp(repeatDelayMinutes, 1, 1440),
        };
        lock (_gate) Items.Add(item);
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
        return item;
    }

    /// <summary>删除待办。</summary>
    public void Remove(string id)
    {
        var item = Items.FirstOrDefault(x => x.Id == id);
        if (item is null) return;
        lock (_gate) Items.Remove(item);
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>标记完成。</summary>
    public void MarkDone(string id)
    {
        var item = Items.FirstOrDefault(x => x.Id == id);
        if (item is null) return;
        item.Done = true;
        item.NextRemindAt = null;
        item.NotifyStatus();
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>稍后提醒：延后 N 分钟再次弹出。</summary>
    public void Snooze(string id, int minutes)
    {
        var item = Items.FirstOrDefault(x => x.Id == id);
        if (item is null) return;
        item.Done = false;
        item.NextRemindAt = DateTime.Now.AddMinutes(Math.Clamp(minutes, 1, 1440));
        item.NotifyStatus();
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void CheckDue()
    {
        var now = DateTime.Now;
        var due = new List<TodoItem>();
        lock (_gate)
        {
            foreach (var item in Items)
            {
                if (item.Done) continue;
                var at = item.NextRemindAt ?? item.DueAt;
                if (now < at) continue;

                item.RemindedTimes++;
                item.NextRemindAt = null;
                if (item.RepeatEnabled && item.RemindedTimes - 1 < item.RepeatCount)
                {
                    item.NextRemindAt = now.AddMinutes(item.RepeatDelayMinutes);
                }
                else
                {
                    item.Done = true;
                }
                item.NotifyStatus();
                due.Add(item);
            }
            if (due.Count > 0) Save();
        }

        if (due.Count == 0) return;
        Changed?.Invoke(this, EventArgs.Empty);
        foreach (var item in due)
        {
            try { ReminderDue?.Invoke(this, item); }
            catch (Exception ex) { _logger.Warning(ex, "待办提醒回调失败：{Title}", item.Title); }
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(StorePath)) return;
            var list = JsonSerializer.Deserialize<List<TodoItem>>(File.ReadAllText(StorePath));
            if (list is null) return;
            foreach (var item in list)
            {
                // 启动时把已过期但未提醒的项保持可触发（不自动跳过）。
                Items.Add(item);
            }
            _logger.Information("待办任务已加载：{Count} 项", Items.Count);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "待办任务读取失败，按空列表处理");
        }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(StoreDir);
            string json;
            lock (_gate) json = JsonSerializer.Serialize(Items, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(StorePath, json);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "待办任务写入失败");
        }
    }
}
