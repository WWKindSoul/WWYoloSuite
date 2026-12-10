using System.Globalization;
using System.IO;
using WWYoloSuite.Models;

namespace WWYoloSuite.Services;

/// <summary>
/// 解析 Ultralytics 训练产出的 results.csv。
/// 按表头名取值（兼容列顺序、表头前导空格、缺列），并容忍训练进程正在写入的半行/共享读。
/// M2.1 只产出 epoch 曲线与最佳 mAP 汇总；逐类指标与混淆矩阵由 M2.2 离线评估补充。
/// seg 训练同时含框 (B) 与 mask (M) 两套指标，分别解析到 Map50* 与 SegMap50*。
/// </summary>
public static class ResultsCsvReader
{
    public static TrainingRunSummary? Read(string csvPath)
    {
        if (string.IsNullOrWhiteSpace(csvPath) || !File.Exists(csvPath))
            return null;

        string[] lines;
        try
        {
            // 允许训练进程仍以写方式打开该文件时读取当前快照（FileShare.ReadWrite）
            using var fs = new FileStream(csvPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs, detectEncodingFromByteOrderMarks: true);
            var list = new List<string>();
            while (!sr.EndOfStream)
                list.Add(sr.ReadLine() ?? string.Empty);
            lines = list.ToArray();
        }
        catch
        {
            return null;
        }

        if (lines.Length == 0 || string.IsNullOrWhiteSpace(lines[0]))
            return null;

        // 表头：去 BOM / 首尾空白，建立 规范化列名 -> 索引
        string[] headers = SplitCsv(lines[0]);
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < headers.Length; i++)
        {
            string h = headers[i].Trim().TrimStart('\uFEFF');
            if (h.Length > 0 && !index.ContainsKey(h))
                index[h] = i;
        }

        int Col(params string[] aliases)
        {
            foreach (string a in aliases)
                if (index.TryGetValue(a, out int idx))
                    return idx;
            return -1;
        }

        int cEpoch = Col("epoch");
        int cTime = Col("time");
        int cBox = Col("train/box_loss");
        int cCls = Col("train/cls_loss");
        int cDfl = Col("train/dfl_loss");
        int cP = Col("metrics/precision(B)", "metrics/precision");
        int cR = Col("metrics/recall(B)", "metrics/recall");
        int cMap50 = Col("metrics/mAP50(B)", "metrics/mAP50");
        int cMap5095 = Col("metrics/mAP50-95(B)", "metrics/mAP50-95");
        // seg 训练的 mask 口径列（仅分割任务存在；不与 (B) 框列混用）
        int cSegP = Col("metrics/precision(M)");
        int cSegR = Col("metrics/recall(M)");
        int cSegMap50 = Col("metrics/mAP50(M)");
        int cSegMap5095 = Col("metrics/mAP50-95(M)");
        int cVBox = Col("val/box_loss");
        int cVCls = Col("val/cls_loss");
        int cVDfl = Col("val/dfl_loss");

        var epochs = new List<EpochMetric>();
        for (int li = 1; li < lines.Length; li++)
        {
            string line = lines[li];
            if (string.IsNullOrWhiteSpace(line))
                continue;

            string[] cells = SplitCsv(line);
            int epoch = cEpoch >= 0 && TryGetInt(cells, cEpoch, out int e) ? e : epochs.Count + 1;

            epochs.Add(new EpochMetric
            {
                Epoch = epoch,
                TimeSeconds = GetDouble(cells, cTime),
                TrainBoxLoss = GetDouble(cells, cBox),
                TrainClsLoss = GetDouble(cells, cCls),
                TrainDflLoss = GetDouble(cells, cDfl),
                Precision = GetDouble(cells, cP),
                Recall = GetDouble(cells, cR),
                Map50 = GetDouble(cells, cMap50),
                Map5095 = GetDouble(cells, cMap5095),
                SegPrecision = GetDouble(cells, cSegP),
                SegRecall = GetDouble(cells, cSegR),
                SegMap50 = GetDouble(cells, cSegMap50),
                SegMap5095 = GetDouble(cells, cSegMap5095),
                ValBoxLoss = GetDouble(cells, cVBox),
                ValClsLoss = GetDouble(cells, cVCls),
                ValDflLoss = GetDouble(cells, cVDfl),
            });
        }

        if (epochs.Count == 0)
        {
            return new TrainingRunSummary
            {
                CsvPath = csvPath,
                RunDir = Path.GetDirectoryName(csvPath),
                EpochCount = 0,
            };
        }

        Best(epochs, e => e.Map50, out int? best50Epoch, out double? best50);
        Best(epochs, e => e.Map5095, out int? best95Epoch, out double? best95);
        Best(epochs, e => e.SegMap50, out int? bestSeg50Epoch, out double? bestSeg50);
        Best(epochs, e => e.SegMap5095, out int? bestSeg95Epoch, out double? bestSeg95);

        return new TrainingRunSummary
        {
            CsvPath = csvPath,
            RunDir = Path.GetDirectoryName(csvPath),
            EpochCount = epochs.Count,
            Epochs = epochs,
            LastMap50 = LastValue(epochs, e => e.Map50),
            LastMap5095 = LastValue(epochs, e => e.Map5095),
            LastTrainBoxLoss = LastValue(epochs, e => e.TrainBoxLoss),
            BestEpochMap50 = best50Epoch,
            BestMap50 = best50,
            BestEpochMap5095 = best95Epoch,
            BestMap5095 = best95,
            LastSegMap50 = LastValue(epochs, e => e.SegMap50),
            LastSegMap5095 = LastValue(epochs, e => e.SegMap5095),
            BestEpochSegMap50 = bestSeg50Epoch,
            BestSegMap50 = bestSeg50,
            BestEpochSegMap5095 = bestSeg95Epoch,
            BestSegMap5095 = bestSeg95,
        };
    }

    private static string[] SplitCsv(string line) => line.Split(',');

    private static double? GetDouble(string[] cells, int col)
    {
        if (col < 0 || col >= cells.Length)
            return null;
        string s = cells[col].Trim();
        if (s.Length == 0)
            return null;
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : null;
    }

    private static bool TryGetInt(string[] cells, int col, out int value)
    {
        value = 0;
        if (col < 0 || col >= cells.Length)
            return false;
        return int.TryParse(cells[col].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static double? LastValue(List<EpochMetric> epochs, Func<EpochMetric, double?> selector)
    {
        for (int i = epochs.Count - 1; i >= 0; i--)
        {
            double? v = selector(epochs[i]);
            if (v.HasValue)
                return v;
        }
        return null;
    }

    /// <summary>取最大值；并列时保留最早达到的 epoch（严格大于才更新）。</summary>
    private static void Best(List<EpochMetric> epochs, Func<EpochMetric, double?> selector,
        out int? epoch, out double? value)
    {
        epoch = null;
        value = null;
        double best = double.NegativeInfinity;
        foreach (var e in epochs)
        {
            double? v = selector(e);
            if (v.HasValue && v.Value > best)
            {
                best = v.Value;
                value = v.Value;
                epoch = e.Epoch;
            }
        }
    }
}
