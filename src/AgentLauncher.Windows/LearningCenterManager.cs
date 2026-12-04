using System.Globalization;
using System.Text;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public static class LearningCenterManager
{
    public const int MaxContextSnippetChars = 4000;

    public static LearningFlashcard ScheduleNextReview(LearningFlashcard card, LearningReviewGrade grade, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(card);
        card.Validate();
        if (!Enum.IsDefined(grade))
            throw new ArgumentOutOfRangeException(nameof(grade), "无效的复习评分。");

        var next = card.Copy();
        var ease = next.EaseFactor;

        switch (grade)
        {
            case LearningReviewGrade.Again:
                next.Repetitions = 0;
                next.IntervalDays = 1;
                ease = Math.Max(1.3, ease - 0.20);
                break;

            case LearningReviewGrade.Hard:
                next.IntervalDays = next.Repetitions switch
                {
                    0 => 1,
                    1 => 2,
                    _ => Math.Max(next.IntervalDays + 1, (int)Math.Round(next.IntervalDays * 1.2, MidpointRounding.AwayFromZero))
                };
                next.Repetitions++;
                ease = Math.Max(1.3, ease - 0.15);
                break;

            case LearningReviewGrade.Good:
                next.IntervalDays = next.Repetitions switch
                {
                    0 => 1,
                    1 => 3,
                    2 => Math.Max(7, (int)Math.Round(next.IntervalDays * ease, MidpointRounding.AwayFromZero)),
                    _ => Math.Max(next.IntervalDays + 1, (int)Math.Round(next.IntervalDays * ease, MidpointRounding.AwayFromZero))
                };
                next.Repetitions++;
                break;

            case LearningReviewGrade.Easy:
                next.IntervalDays = next.Repetitions switch
                {
                    0 => 3,
                    1 => Math.Max(7, (int)Math.Round(3 * ease * 1.3, MidpointRounding.AwayFromZero)),
                    _ => Math.Max(next.IntervalDays + 2, (int)Math.Round(next.IntervalDays * ease * 1.3, MidpointRounding.AwayFromZero))
                };
                next.Repetitions++;
                ease = Math.Min(5.0, ease + 0.15);
                break;
        }

        next.IntervalDays = Math.Clamp(next.IntervalDays, 1, 36500);
        next.EaseFactor = Math.Round(Math.Clamp(ease, 1.3, 5.0), 2, MidpointRounding.AwayFromZero);
        next.NextReviewUtc = now.ToUniversalTime().AddDays(next.IntervalDays);
        return next;
    }

    public static IReadOnlyList<LearningFlashcard> GetDueFlashcards(IEnumerable<LearningFlashcard> cards, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(cards);
        var utcNow = now.ToUniversalTime();
        return cards
            .Where(card => card is not null && card.NextReviewUtc <= utcNow)
            .OrderBy(card => card.NextReviewUtc)
            .ThenBy(card => card.Repetitions)
            .ThenBy(card => card.Topic, StringComparer.Ordinal)
            .ToList();
    }

    public static string BuildStudyPrompt(string topic, string mode, string? contextSnippet = null)
    {
        if (string.IsNullOrWhiteSpace(topic))
            throw new ArgumentException("学习主题不能为空。", nameof(topic));

        var normalizedMode = (mode ?? "").Trim().ToLowerInvariant();
        var (modeTitle, instructions) = normalizedMode switch
        {
            "socratic" or "苏格拉底" => (
                "苏格拉底式提问（Socratic）",
                new[]
                {
                    "1. 不要直接给出完整答案，而是通过循序渐进的提问引导我自主思考。",
                    "2. 每次只提出 1–2 个关键问题，等待我的回答后再指出盲区或继续深入。",
                    "3. 在关键节点请我用自己的话总结核心概念，以验证真正理解。"
                }),
            "quiz" or "测验" => (
                "互动测验（Quiz）",
                new[]
                {
                    "1. 围绕该主题设计 3–5 道由易到难的测验题，涵盖概念辨析与实际场景应用。",
                    "2. 逐题出题并等待我作答，暂不提前剧透答案。",
                    "3. 我作答后给出判定、详细解析与常见误区提示，并总结薄弱项。"
                }),
            _ => (
                "分步引导（Guided）",
                new[]
                {
                    "1. 将该主题拆解为由浅入深的 3–5 个阶段性学习目标。",
                    "2. 每个阶段先用清晰简洁的语言讲透核心原理，再给出最小可理解示例。",
                    "3. 每完成一个阶段后向我确认掌握情况，再决定是否进入下一阶段。"
                })
        };

        var sb = new StringBuilder();
        sb.AppendLine($"# AI 学习中心 - {modeTitle}");
        sb.AppendLine($"- **学习主题**：{topic.Trim()}");
        sb.AppendLine($"- **学习模式**：{modeTitle}");
        sb.AppendLine();
        sb.AppendLine("## 互动规则");
        foreach (var line in instructions)
            sb.AppendLine(line);

        if (!string.IsNullOrWhiteSpace(contextSnippet))
        {
            var (bounded, truncated) = TruncateSafely(contextSnippet, MaxContextSnippetChars);
            sb.AppendLine();
            sb.AppendLine("## 参考上下文");
            sb.AppendLine(bounded);
            if (truncated)
                sb.AppendLine($"\n> 提示：参考上下文超过 {MaxContextSnippetChars} 字符，已安全截断。");
        }

        return sb.ToString().TrimEnd();
    }

    public static string ExportTrackToMarkdown(LearningTrack track, IEnumerable<LearningFlashcard> cards)
    {
        ArgumentNullException.ThrowIfNull(track);
        ArgumentNullException.ThrowIfNull(cards);
        track.Validate();

        var cardList = cards.Where(card => card is not null).ToList();
        var completedCount = track.Chapters.Count(chapter => chapter.Completed);

        var sb = new StringBuilder();
        sb.AppendLine($"# {track.Topic}");
        sb.AppendLine();
        sb.AppendLine($"- **目标技术栈**：{(string.IsNullOrWhiteSpace(track.TargetStack) ? "未指定" : track.TargetStack)}");
        sb.AppendLine($"- **创建时间（UTC）**：{track.CreatedAtUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}");
        sb.AppendLine($"- **章节进度**：{completedCount}/{track.Chapters.Count}");
        sb.AppendLine();
        sb.AppendLine("## 学习章节");
        sb.AppendLine();

        if (track.Chapters.Count == 0)
        {
            sb.AppendLine("暂无章节。");
        }
        else
        {
            foreach (var chapter in track.Chapters)
            {
                var mark = chapter.Completed ? "x" : " ";
                sb.AppendLine($"### [{mark}] {chapter.Title}");
                sb.AppendLine();
                if (chapter.Objectives.Count > 0)
                {
                    sb.AppendLine("**学习目标：**");
                    foreach (var objective in chapter.Objectives)
                        sb.AppendLine($"- {objective}");
                    sb.AppendLine();
                }
                if (!string.IsNullOrWhiteSpace(chapter.Notes))
                {
                    sb.AppendLine("**学习笔记：**");
                    sb.AppendLine(chapter.Notes);
                    sb.AppendLine();
                }
            }
        }

        sb.AppendLine("## 复习闪卡");
        sb.AppendLine();

        if (cardList.Count == 0)
        {
            sb.AppendLine("暂无闪卡。");
        }
        else
        {
            foreach (var card in cardList)
            {
                sb.AppendLine($"### 问：{card.Question}");
                sb.AppendLine();
                sb.AppendLine($"- **主题**：{card.Topic}");
                sb.AppendLine($"- **答案**：{card.Answer}");
                sb.AppendLine($"- **间隔 / 难度 / 次数**：{card.IntervalDays} 天 / {card.EaseFactor.ToString("F2", CultureInfo.InvariantCulture)} / {card.Repetitions} 次");
                sb.AppendLine($"- **下次复习（UTC）**：{card.NextReviewUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}");
                sb.AppendLine();
            }
        }

        return sb.ToString().TrimEnd() + "\n";
    }

    private static (string Text, bool Truncated) TruncateSafely(string value, int maxChars)
    {
        if (value.Length <= maxChars)
            return (value, false);

        var limit = maxChars;
        if (limit > 0 && char.IsHighSurrogate(value[limit - 1]))
            limit--;

        return (value[..limit], true);
    }
}
