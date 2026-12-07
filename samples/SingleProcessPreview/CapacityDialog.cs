using System.Drawing;
using System.Windows.Forms;

namespace SingleProcessPreview;

// Independent, read-only timeline. The only input is a second in the fixed scenario.
internal sealed class CapacityDialog : Form
{
    internal CapacityDialog()
    {
        Text = "容量演示";
        Name = nameof(CapacityDialog);
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(626, 402);
        MinimumSize = new Size(440, 330);
        BackColor = Color.White;
        var accent = Color.FromArgb(0, 100, 98);
        var muted = Color.FromArgb(78, 101, 120);
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(18, 12, 18, 14),
            ColumnCount = 1, RowCount = 4 };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 43));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 68));
        Controls.Add(panel);
        var title = new Label { Text = "虚构资源的容量变化", Dock = DockStyle.Fill, AutoEllipsis = true,
            ForeColor = accent, Font = SystemFonts.CaptionFont, TextAlign = ContentAlignment.MiddleLeft };
        var about = new Label { Text = "独立演示 · 非任务实时数据。选择时间点可查看当时的资源变化。",
            Dock = DockStyle.Fill, ForeColor = muted, TextAlign = ContentAlignment.MiddleLeft };
        var table = new DataGridView
        {
            Name = "capacityTimeline", AccessibleName = "独立容量演示时间线",
            Dock = DockStyle.Fill, Margin = new Padding(0, 2, 0, 2), ReadOnly = true,
            AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
            RowHeadersVisible = false, MultiSelect = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, AutoGenerateColumns = false,
            BackgroundColor = Color.White, BorderStyle = BorderStyle.None, EnableHeadersVisualStyles = false,
            CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal, ColumnHeadersHeight = 32,
            GridColor = Color.FromArgb(225, 232, 238)
        };
        table.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(244, 247, 250);
        table.ColumnHeadersDefaultCellStyle.ForeColor = muted;
        table.DefaultCellStyle.SelectionBackColor = Color.FromArgb(220, 241, 238);
        table.DefaultCellStyle.SelectionForeColor = Color.FromArgb(9, 68, 72);
        table.RowTemplate.Height = 30;
        foreach (var name in new[] { "时间（秒）", "资源总数", "可用", "排空中", "缺口" })
            table.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = name, MinimumWidth = 58,
                SortMode = DataGridViewColumnSortMode.NotSortable });
        var note = new Label { Name = "capacityNote", AccessibleName = "所选时间点的说明",
            Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = muted,
            UseMnemonic = false, Padding = new Padding(3, 4, 3, 2) };
        panel.Controls.Add(title, 0, 0);
        panel.Controls.Add(about, 0, 1);
        panel.Controls.Add(table, 0, 2);
        panel.Controls.Add(note, 0, 3);

        foreach (int second in CapacityScenario.Points)
        {
            var snap = CapacityScenario.At(second);
            int index = table.Rows.Add(snap.Seconds, snap.Total, snap.Available, snap.Draining, snap.Shortfall);
            table.Rows[index].Tag = snap.Note;
        }
        void DescribeSelection() => note.Text = table.CurrentRow is {} row
            ? $"第 {row.Cells[0].Value} 秒  ·  {row.Tag}" : "请选中一个时间点。";
        table.SelectionChanged += (_, _) => DescribeSelection();
        if (table.Rows.Count > 0) table.CurrentCell = table.Rows[0].Cells[0];
        DescribeSelection();
    }
}
