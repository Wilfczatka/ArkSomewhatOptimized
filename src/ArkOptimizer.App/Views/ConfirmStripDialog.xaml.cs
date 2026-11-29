using System.Text;
using System.Windows;
using ArkOptimizer.Core.Models;

namespace ArkOptimizer.App.Views;

public partial class ConfirmStripDialog : Window
{
    public ConfirmStripDialog(SafeStripPlan plan)
    {
        InitializeComponent();

        TotalSizeText.Text = ByteFormatter.Format(plan.TotalEstimatedBytes);

        var modeParts = new List<string>();
        if (plan.MapsToRemove.Count > 0)
            modeParts.Add("Maps: Permanent Delete");
        if (plan.LanguagesToRemove.Count > 0 || plan.FilesToRemove.Count > 0)
            modeParts.Add(plan.UseRecycleBinForSmallFiles
                ? "Small files (languages/movies/backups/logs): Recycle Bin"
                : "Small files: Permanent Delete");

        SummaryModeText.Text = string.Join("  |  ", modeParts);

        int movieCount = plan.FilesToRemove.Count(f => f.Category == StripCategory.Movie);
        int sm4Count = plan.FilesToRemove.Count(f => f.Category == StripCategory.Sm4Shader);
        int bloatCount = plan.FilesToRemove.Count(f => f.Category == StripCategory.SingleplayerBloat);
        int bakCount = plan.FilesToRemove.Count(f => f.Category == StripCategory.SaveBackup);
        int logCount = plan.FilesToRemove.Count(f => f.Category == StripCategory.LogsAndCrashes);

        SummaryCountsText.Text =
            $"Maps: {plan.MapsToRemove.Count}  •  SM4: {sm4Count}  •  SP Bloat: {bloatCount}  •  Languages: {plan.LanguagesToRemove.Count}  •  Movies: {movieCount}  •  Backups: {bakCount}  •  Logs: {logCount}";

        if (plan.MapsToRemove.Any(m => m.IsBaseMapWarning))
            BaseMapWarningBanner.Visibility = Visibility.Visible;

        var sb = new StringBuilder();
        if (plan.MapsToRemove.Count > 0)
        {
            sb.AppendLine("=== UNUSED MAPS (PERMANENT DELETE) ===");
            foreach (var m in plan.MapsToRemove)
                sb.AppendLine($"  [MAP] {m.DisplayName} — {ByteFormatter.Format(m.TotalPhysicalBytes)} ({m.FileCount:N0} files)");
            sb.AppendLine();
        }

        if (plan.LanguagesToRemove.Count > 0)
        {
            sb.AppendLine("=== UNUSED LOCALIZATIONS ===");
            foreach (var l in plan.LanguagesToRemove)
                sb.AppendLine($"  [LANG] {l.DisplayName} — {ByteFormatter.Format(l.TotalPhysicalBytes)}");
            sb.AppendLine();
        }

        if (plan.FilesToRemove.Count > 0)
        {
            sb.AppendLine($"=== SELECTED FILES ({plan.FilesToRemove.Count:N0}) ===");
            foreach (var f in plan.FilesToRemove.Take(60))
                sb.AppendLine($"  [{f.Category}] {f.RelativePath} ({ByteFormatter.Format(f.PhysicalBytes)})");

            if (plan.FilesToRemove.Count > 60)
                sb.AppendLine($"  ... and {plan.FilesToRemove.Count - 60:N0} more files.");
        }

        DetailsListText.Text = sb.ToString();
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
