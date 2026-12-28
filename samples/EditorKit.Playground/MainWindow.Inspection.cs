using System.Globalization;
using Avalonia.Controls;
using Avalonia.Media;
using EditorKit.Core;

namespace EditorKit.Playground;

public sealed partial class MainWindow
{
    private bool planVisible;

    private void TogglePlan()
    {
        bool show = !planVisible;
        DismissInspection();
        if (show && PlanButton.IsVisible && !current.Document.IsModified)
        {
            var plan = StoreCatalog.SamplePlan(current.Document.Snapshot);
            OpenInspection("Query plan", "PostgreSQL  /  Sample estimates");
            PlanButton.Classes.Add("current");
            planVisible = true;
            ViewA.Language = ViewB.Language = StoreCatalog.PostgreSql(plan);
            AddRow("Operation", "Relation", "Index", "Est. rows", "Total cost", header: true);
            foreach (var node in plan.Nodes)
                AddRow(node.Operation, node.Relation, node.Index, node.EstimatedRows?.ToString("N0", CultureInfo.CurrentCulture),
                    node.TotalCost?.ToString("N2", CultureInfo.CurrentCulture), indent: node.Depth, accent: node.HasFilter ? "Amber" : "Ink");
        }
        active.Focus();
    }

    private void AddRow(string name, string? relation, string? index, string? rows, string? cost,
        bool header = false, int indent = 0, string accent = "Ink")
    {
        var row = new Grid { ColumnDefinitions = new("2*,*,*,92,108"), Height = 26, Margin = new(0, 0, 20, 0) };
        string?[] labels = [name, relation, index, rows, cost];
        for (int i = 0; i < labels.Length; i++)
        {
            var block = new TextBlock
            {
                Text = labels[i], FontSize = header ? 12 : 13, TextTrimming = TextTrimming.CharacterEllipsis,
                TextAlignment = i >= 3 ? TextAlignment.Right : TextAlignment.Left,
                Margin = new(i == 0 ? indent * 16 : 0, 0, 0, 0)
            };
            block.Bind(TextBlock.ForegroundProperty, block.GetResourceObservable(header ? "Muted" :
                i == 0 ? accent : i == 2 ? "Blue" : "Soft"));
            Grid.SetColumn(block, i);
            row.Children.Add(block);
        }
        InspectionRows.Children.Add(row);
    }

    private void OpenInspection(string title, string detail)
    {
        InspectionTitle.Text = title;
        InspectionDetail.Text = detail;
        Inspection.IsVisible = true;
        current.Document.Changed += InvalidateInspection;
    }

    private void InvalidateInspection(TextChange change) => DismissInspection();

    private void DismissInspection()
    {
        if (!Inspection.IsVisible) return;
        CancelRename();
        current.Document.Changed -= InvalidateInspection;
        Inspection.IsVisible = false;
        InspectionRows.Children.Clear();
        if (!planVisible) return;
        planVisible = false;
        PlanButton.Classes.Remove("current");
        ViewA.Language = ViewB.Language = current.Services;
    }
}
