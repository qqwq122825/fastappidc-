using System.Drawing;
using System.Windows.Forms;
using Node.Contracts;

namespace Node.Host;

internal sealed partial class LauncherForm
{
    internal static object ExportCategoryUiContract()
    {
        var view = new DataFileView { Name = "Synthetic category fixture", RowsCommitted = 100,
            Counts = new() { ["PasswordCorrect"] = 20, ["NotExists"] = 30, ["Other"] = 50 } };
        using var picker = new ExportCategoryPicker(view, ["PasswordCorrect", "NotExists", "Other"]);
        return picker.ExerciseSelectionContract();
    }
    /// <summary>v31: before an "all" bundle export the operator ticks off whole
    /// categories (for example NotExists), so the ZIP only carries what is wanted.
    /// Every active category starts checked; unchecking one excludes it.</summary>
    private sealed class ExportCategoryPicker : Form
    {
        private readonly CheckedListBox list = new() { Dock = DockStyle.Fill, CheckOnClick = true, IntegralHeight = false, Font = new Font("Microsoft YaHei UI", 9F) };
        private readonly Label hint = new() { Dock = DockStyle.Top, AutoSize = false, Height = 42, ForeColor = Color.DimGray };
        private readonly Button ok = new() { Text = "导出所选分类", AutoSize = true, DialogResult = DialogResult.OK };
        private readonly Button cancel = new() { Text = "取消", AutoSize = true, DialogResult = DialogResult.Cancel };
        private readonly string[] categories;
        private readonly DataFileView view;

        public ExportCategoryPicker(DataFileView view, string[] categories)
        {
            this.view = view; this.categories = categories;
            Text = "导出全部结果：选择要包含的分类";
            ClientSize = new Size(420, 380); MinimumSize = new Size(360, 300);
            StartPosition = FormStartPosition.CenterParent; FormBorderStyle = FormBorderStyle.Sizable;
            Font = new Font("Microsoft YaHei UI", 9F); BackColor = Color.White;
            hint.Text = "取消勾选的分类不会写进导出包。\n当前任务：" + view.Name;
            hint.Padding = new Padding(10, 8, 10, 0);
            list.Padding = new Padding(10, 4, 10, 4);
            foreach (var category in categories)
                list.Items.Add(new CategoryRow(category, view.Counts.GetValueOrDefault(category)), true);
            list.ItemCheck += (_, _) => BeginInvoke(new Action(RefreshState));
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 46, Padding = new Padding(10, 8, 10, 8) };
            buttons.Controls.Add(ok); buttons.Controls.Add(cancel);
            Controls.Add(list); Controls.Add(hint); Controls.Add(buttons);
            AcceptButton = ok; CancelButton = cancel;
            RefreshState();
        }
        public string[] ExcludedCategories
        {
            get
            {
                var result = new List<string>();
                for (var i = 0; i < list.Items.Count; i++) if (list.GetItemChecked(i) == false) result.Add(categories[i]);
                return [.. result];
            }
        }
        internal object Contract() => new
        {
            categories = categories,
            labels = list.Items.Cast<CategoryRow>().Select(item => item.ToString()).ToArray(),
            allCheckedByDefault = Enumerable.Range(0, list.Items.Count).All(index => list.GetItemChecked(index)),
            keptRows = categories.Where((_, index) => list.GetItemChecked(index)).Sum(item => view.Counts.GetValueOrDefault(item)),
            okEnabled = ok.Enabled,
            totalRows = view.Counts.GetValueOrDefault("all") == 0 ? view.RowsCommitted : view.Counts.Values.Sum()
        };
        internal object ExerciseSelectionContract()
        {
            _ = Handle; // ItemCheck posts to this real WinForms handle, as in the dialog.
            var allCheckedByDefault = list.CheckedItems.Count == 3 && ExcludedCategories.Length == 0 && ok.Enabled;
            list.SetItemChecked(1, false); RefreshState();
            var exclusionCorrect = ExcludedCategories.SequenceEqual(new[] { "NotExists" }) && hint.Text.Contains("70");
            for (var i = 0; i < list.Items.Count; i++) list.SetItemChecked(i, false);
            RefreshState(); var emptySelectionDisabled = !ok.Enabled && ExcludedCategories.Length == 3;
            list.SetItemChecked(0, true); RefreshState();
            var singleSelectionCorrect = ok.Enabled && ExcludedCategories.SequenceEqual(new[] { "NotExists", "Other" }) && hint.Text.Contains("20");
            var cancelAvailable = cancel.DialogResult == DialogResult.Cancel && CancelButton == cancel;
            if (!(allCheckedByDefault && exclusionCorrect && emptySelectionDisabled && singleSelectionCorrect && cancelAvailable))
                throw new InvalidOperationException("Export category checkbox contract failed.");
            return new { allCheckedByDefault, exclusionCorrect, emptySelectionDisabled, singleSelectionCorrect, cancelAvailable, externalRequests = 0 };
        }
        private void RefreshState()
        {
            var kept = Enumerable.Range(0, list.Items.Count).Count(index => list.GetItemChecked(index));
            ok.Enabled = kept > 0;
            hint.Text = kept == 0
                ? "至少保留一个分类。\n当前任务：" + view.Name
                : $"保留 {kept} 个分类，共 {categories.Where((_, index) => list.GetItemChecked(index)).Sum(item => view.Counts.GetValueOrDefault(item)):N0} 行。\n取消勾选的分类不会写进导出包。";
        }
        private sealed record CategoryRow(string Name, long Rows)
        {
            public override string ToString() => FileStatusStatic(Name) + $"（{Rows:N0} 行）";
        }
        private static string FileStatusStatic(string state) => state switch
        {
            "Skipped" => "已跳过", "PasswordCorrect" => "密码正确", "PasswordIncorrect" => "密码错误", "NotActivated" => "未激活",
            "Locked" => "锁定", "TwoFactor" => "双重验证", "NotExists" => "不存在", "Timeout" => "超时", "Other" => "其他",
            "Parsed" => "已解析（未业务校验）", "Empty" => "空行", "InvalidUtf8" => "编码错误", "TooLong" => "行过长", _ => state
        };
    }
}
