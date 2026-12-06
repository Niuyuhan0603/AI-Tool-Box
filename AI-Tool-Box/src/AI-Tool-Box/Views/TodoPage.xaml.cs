using AI_Tool_Box.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AI_Tool_Box.Views;

/// <summary>待办任务页：创建定时提醒（可重复延时），并管理待办列表。</summary>
public sealed partial class TodoPage : Page
{
    private readonly TodoService _todo;

    public TodoPage()
    {
        InitializeComponent();
        _todo = App.Services.GetRequiredService<TodoService>();
        _todo.Start();
        TodoList.ItemsSource = _todo.Items;

        var initial = DateTime.Now.AddMinutes(5);
        TaskDatePicker.Date = new DateTimeOffset(initial.Date);
        TaskTimePicker.SelectedTime = initial.TimeOfDay;
    }

    private void OnAddClick(object sender, RoutedEventArgs e)
    {
        var date = TaskDatePicker.Date.Date;
        var time = TaskTimePicker.SelectedTime ?? DateTime.Now.TimeOfDay;
        var due = date + time;
        if (due <= DateTime.Now)
        {
            due = DateTime.Now.AddMinutes(1);
        }

        var count = double.IsNaN(RepeatCountBox.Value) ? 0 : (int)RepeatCountBox.Value;
        var delay = double.IsNaN(RepeatDelayBox.Value) ? 5 : (int)RepeatDelayBox.Value;
        _todo.Add(TitleBox.Text, due, RepeatSwitch.IsOn, count, delay);
        TitleBox.Text = string.Empty;
    }

    private void OnDoneClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string id) _todo.MarkDone(id);
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string id) _todo.Remove(id);
    }
}
