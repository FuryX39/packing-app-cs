using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using WarehousePacking.Services;

namespace WarehousePacking.Views;

public partial class MainWindow
{
    private const int ProductivityTabIndex = 6;
    private readonly ObservableCollection<ProductivityDayRow> _productivityDays = [];
    private bool _productivityTabTransition;
    private int _lastRegularTabIndex;
    private int _productivityLoadVersion;
    private string _productivityPassword = "";
    private readonly SellerHubEarnings _sellerHub = new();
    private DateTime _productivityMonth =
        new(DateTime.Today.Year, DateTime.Today.Month, 1);

    private void InitializeProductivity()
    {
        ProductivityDays.ItemsSource = _productivityDays;
        ProductivityMonthText.Text = _productivityMonth.ToString("MMMM yyyy");
    }

    private bool HandleProductivityTabChange()
    {
        if (_productivityTabTransition)
            return true;
        if (Tabs.SelectedIndex == ProductivityTabIndex)
        {
            _tasksTimer.Stop();
            _ = EnterProductivityAsync();
            return true;
        }

        LockProductivity();
        _lastRegularTabIndex = Tabs.SelectedIndex;
        return false;
    }

    private async Task EnterProductivityAsync()
    {
        var prompt = new PasswordPromptWindow { Owner = this };
        var ok = prompt.ShowDialog() == true;
        if (!ok)
        {
            ReturnFromProductivity();
            return;
        }

        KeepProductivityTab();
        _productivityPassword = prompt.Password;
        try
        {
            await LoadProductivityAsync();
            KeepProductivityTab();
        }
        catch (Exception exc)
        {
            KeepProductivityTab();
            var message = exc is ApiException { StatusCode: 401 }
                ? "Неверный пароль текущего аккаунта."
                : exc.Message;
            MessageBox.Show(this, message, "Моя выработка",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            ReturnFromProductivity();
        }
    }

    private void KeepProductivityTab()
    {
        if (Tabs.SelectedIndex == ProductivityTabIndex)
            return;
        _productivityTabTransition = true;
        Tabs.SelectedIndex = ProductivityTabIndex;
        _productivityTabTransition = false;
    }

    private async Task LoadProductivityAsync()
    {
        if (_productivityPassword.Length == 0)
            return;

        var loadVersion = ++_productivityLoadVersion;
        SetStatus("Загрузка выработки...");
        var year = _productivityMonth.Year;
        var month = _productivityMonth.Month;
        var dataTask = _client.GetMyProductivityAsync(_productivityPassword, year, month);
        var hubTask = _sellerHub.ForUserAsync(_config.IntegrationToken, _userId, year, month);
        await Task.WhenAll(dataTask, hubTask);
        var data = dataTask.Result;
        var hub = hubTask.Result;
        if (loadVersion != _productivityLoadVersion ||
            Tabs.SelectedIndex != ProductivityTabIndex)
            return;

        _productivityDays.Clear();
        if (hub.HasAmount)
        {
            var hubPay = FormatPay(hub.Amount);
            _productivityDays.Add(new ProductivityDayRow(
                "Seller Hub",
                0,
                hubPay,
                [
                    new ProductivityTaskRow(
                        "",
                        "",
                        0,
                        "Seller Hub",
                        "Начисление за месяц",
                        0,
                        hubPay,
                        false,
                        [],
                        "",
                        $"{hubPay} ₽"),
                ],
                $"{hubPay} ₽"));
        }
        foreach (var day in data.Arr("days"))
        {
            var tasks = day.Arr("tasks")
                .Select(task => new ProductivityTaskRow(
                    day.Str("date"),
                    task.Str("task_type"),
                    task.Int("task_id"),
                    task.Str("task_type_name"),
                    task.Str("task_data"),
                    task.Int("quantity"),
                    task.Str("pay"),
                    task.Flag("has_own_work") || !task.Has("has_own_work"),
                    task.IntArr("packer_user_ids"),
                    task.Str("shared_from")))
                .ToList();
            _productivityDays.Add(new ProductivityDayRow(
                day.Str("display_date"),
                day.Int("quantity"),
                day.Str("pay"),
                tasks));
        }

        ProductivityMonthText.Text = _productivityMonth.ToString("MMMM yyyy");
        var ownPay = data.Str("total_pay");
        var hasOwnPay = !string.IsNullOrWhiteSpace(ownPay);
        var totalPay = hasOwnPay || hub.HasAmount
            ? FormatPay(ParsePay(ownPay) + (hub.HasAmount ? hub.Amount : 0))
            : "";
        ProductivityTotalText.Text = string.IsNullOrWhiteSpace(totalPay)
            ? $"Всего: {data.Int("total_quantity")} шт."
            : $"Всего: {data.Int("total_quantity")} шт.  {totalPay} ₽";
        ProductivityEmptyText.Visibility =
            _productivityDays.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SetStatus(hub.Note.Length == 0
            ? "Выработка загружена"
            : $"Выработка загружена. {hub.Note}");
    }

    private static decimal ParsePay(string raw)
    {
        var text = (raw ?? "").Trim().Replace(" ", "").Replace("₽", "").Replace(',', '.');
        return decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var value)
            ? value
            : 0;
    }

    private static string FormatPay(decimal value)
    {
        var rounded = decimal.Round(value, 2, MidpointRounding.AwayFromZero);
        return rounded == decimal.Truncate(rounded)
            ? decimal.Truncate(rounded).ToString(CultureInfo.InvariantCulture)
            : rounded.ToString("0.00", CultureInfo.InvariantCulture);
    }

    private void LockProductivity()
    {
        _productivityLoadVersion++;
        _productivityPassword = "";
        _productivityDays.Clear();
        if (IsInitialized)
        {
            ProductivityTotalText.Text = "";
            ProductivityEmptyText.Visibility = Visibility.Collapsed;
        }
    }

    private void ReturnFromProductivity()
    {
        LockProductivity();
        _productivityTabTransition = true;
        Tabs.SelectedIndex = Math.Max(0, _lastRegularTabIndex);
        _productivityTabTransition = false;
    }

    private void OnProductivityTaskContextOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement element ||
            element.DataContext is not ProductivityTaskRow row)
        {
            e.Handled = true;
            return;
        }
        if (!row.HasOwnWork)
            e.Handled = true;
    }

    private async void OnProductivityTaskPackers(object sender, RoutedEventArgs e)
    {
        var menu = (sender as MenuItem)?.Parent as ContextMenu;
        var row = (menu?.PlacementTarget as FrameworkElement)?.DataContext as ProductivityTaskRow;
        if (row is null || !row.HasOwnWork)
            return;
        try
        {
            var employees = await _client.GetProductivityEmployeesAsync();
            var selected = new HashSet<int>(row.PackerUserIds);
            var choices = employees
                .Select(item => new PackerChoice
                {
                    Id = item.Int("id"),
                    Name = item.Str("display_name", item.Str("login", "Сотрудник")),
                    IsChecked = selected.Contains(item.Int("id")),
                })
                .Where(item => item.Id > 0 && item.Id != _userId)
                .ToList();
            var dialog = new ProductivityPackersWindow(
                $"{row.TaskType} · {row.TaskData}",
                choices)
            {
                Owner = this,
            };
            if (dialog.ShowDialog() != true)
                return;
            await _client.SetProductivityPackersAsync(
                _productivityPassword,
                row.Date,
                row.TaskTypeId,
                row.TaskId,
                dialog.SelectedIds);
            await LoadProductivityAsync();
        }
        catch (Exception exc)
        {
            MessageBox.Show(this, exc.Message, "Упаковщики",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void OnProductivityReload(object sender, RoutedEventArgs e)
    {
        try
        {
            await LoadProductivityAsync();
        }
        catch (Exception exc)
        {
            if (Tabs.SelectedIndex != ProductivityTabIndex)
                return;
            MessageBox.Show(this, exc.Message, "Моя выработка",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnProductivityPreviousMonth(object sender, RoutedEventArgs e)
    {
        _productivityMonth = _productivityMonth.AddMonths(-1);
        ProductivityMonthText.Text = _productivityMonth.ToString("MMMM yyyy");
        OnProductivityReload(sender, e);
    }

    private void OnProductivityNextMonth(object sender, RoutedEventArgs e)
    {
        _productivityMonth = _productivityMonth.AddMonths(1);
        ProductivityMonthText.Text = _productivityMonth.ToString("MMMM yyyy");
        OnProductivityReload(sender, e);
    }
}

public sealed record ProductivityTaskRow(
    string Date,
    string TaskTypeId,
    int TaskId,
    string TaskType,
    string TaskData,
    int Quantity,
    string PayText,
    bool HasOwnWork,
    IReadOnlyList<int> PackerUserIds,
    string SharedFrom,
    string LineText = "")
{
    public string QuantityText =>
        !string.IsNullOrWhiteSpace(LineText)
            ? LineText
            : string.IsNullOrWhiteSpace(PayText) ? $"{Quantity} шт." : $"{Quantity} шт.  {PayText} ₽";
}

public sealed record ProductivityDayRow(
    string Date,
    int Quantity,
    string PayText,
    IReadOnlyList<ProductivityTaskRow> Tasks,
    string SummaryText = "")
{
    public string QuantityText =>
        !string.IsNullOrWhiteSpace(SummaryText)
            ? SummaryText
            : string.IsNullOrWhiteSpace(PayText) ? $"{Quantity} шт." : $"{Quantity} шт.  {PayText} ₽";
}
