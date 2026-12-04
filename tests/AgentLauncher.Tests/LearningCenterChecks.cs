using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class LearningCenterChecks
{
    public static void Run(Action<string, Action> test)
    {
        static void Assert(bool condition, string message)
        {
            if (!condition)
                throw new Exception(message);
        }

        static void Throws<T>(Action action, string message) where T : Exception
        {
            try
            {
                action();
            }
            catch (Exception error)
            {
                if (error is T)
                    return;
                throw new Exception($"{message}（实际抛出 {error.GetType().Name}）", error);
            }
            throw new Exception($"{message}（未抛出预期异常）");
        }

        test("G1 LearningTrack and LearningFlashcard validate and deep copy", () =>
        {
            var track = new LearningTrack
            {
                Topic = "异步编程进阶",
                TargetStack = ".NET 8 / C# 12",
                Chapters =
                [
                    new LearningChapter
                    {
                        Title = "Task 与 ValueTask",
                        Objectives = ["理解状态机开销", "掌握 ValueTask 使用边界"],
                        Completed = true,
                        Notes = "避免多次 await 同一个 ValueTask。"
                    }
                ]
            };
            track.Validate();

            var trackCopy = track.Copy();
            trackCopy.Topic = "已修改主题";
            trackCopy.Chapters[0].Title = "已修改章节";
            trackCopy.Chapters[0].Objectives.Add("新增目标");

            Assert(track.Topic == "异步编程进阶", "LearningTrack.Copy 应独立复制 Topic");
            Assert(track.Chapters[0].Title == "Task 与 ValueTask", "LearningTrack.Copy 应深拷贝章节标题");
            Assert(track.Chapters[0].Objectives.Count == 2, "LearningTrack.Copy 应深拷贝章节目标列表");

            var invalidTrack = track.Copy();
            invalidTrack.Topic = "   ";
            Throws<InvalidDataException>(invalidTrack.Validate, "空白学习主题应被拒绝");

            var duplicateChapterTrack = track.Copy();
            duplicateChapterTrack.Chapters.Add(duplicateChapterTrack.Chapters[0].Copy());
            Throws<InvalidDataException>(duplicateChapterTrack.Validate, "重复章节 ID 应被拒绝");

            var card = new LearningFlashcard
            {
                Topic = "异步编程",
                Question = "为什么不能对同一个 ValueTask 多次 await？",
                Answer = "底层可能复用 IValueTaskSource 对象。",
                IntervalDays = 1,
                EaseFactor = 2.5,
                Repetitions = 1
            };
            card.Validate();

            var cardCopy = card.Copy();
            cardCopy.Question = "其他问题";
            cardCopy.IntervalDays = 99;
            Assert(card.Question != cardCopy.Question && card.IntervalDays == 1, "LearningFlashcard.Copy 应独立复制字段");

            var badCard = card.Copy();
            badCard.EaseFactor = 1.0;
            Throws<InvalidDataException>(badCard.Validate, "过小的 EaseFactor 应被拒绝");

            var emptyQuestion = card.Copy();
            emptyQuestion.Question = "";
            Throws<InvalidDataException>(emptyQuestion.Validate, "空问题闪卡应被拒绝");
        });

        test("G2 ScheduleNextReview advances Good/Easy and resets Again, GetDueFlashcards filters due items", () =>
        {
            var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
            var card = new LearningFlashcard
            {
                Topic = " spaced-repetition ",
                Question = "SM-2 核心思想是什么？",
                Answer = "根据回忆难易度动态拉长复习间隔。",
                NextReviewUtc = now
            };

            var step1 = LearningCenterManager.ScheduleNextReview(card, LearningReviewGrade.Good, now);
            Assert(step1.IntervalDays == 1 && step1.Repetitions == 1, "首次 Good 应设为 1 天");
            Assert(step1.NextReviewUtc == now.AddDays(1), "首次 Good 下次复习时间不正确");

            var step2 = LearningCenterManager.ScheduleNextReview(step1, LearningReviewGrade.Good, step1.NextReviewUtc);
            Assert(step2.IntervalDays == 3 && step2.Repetitions == 2, "第二次 Good 应设为 3 天");

            var step3 = LearningCenterManager.ScheduleNextReview(step2, LearningReviewGrade.Good, step2.NextReviewUtc);
            Assert(step3.IntervalDays >= 7 && step3.Repetitions == 3, "第三次 Good 应达到 7 天及以上");

            var easyStep = LearningCenterManager.ScheduleNextReview(step2, LearningReviewGrade.Easy, step2.NextReviewUtc);
            Assert(easyStep.IntervalDays >= step3.IntervalDays && easyStep.EaseFactor > step2.EaseFactor, "Easy 应比 Good 给出更大间隔并提高 EaseFactor");

            var reset = LearningCenterManager.ScheduleNextReview(step3, LearningReviewGrade.Again, step3.NextReviewUtc);
            Assert(reset.IntervalDays == 1 && reset.Repetitions == 0, "Again 应将间隔重置为 1 天并清零重复次数");
            Assert(reset.EaseFactor < step3.EaseFactor && reset.EaseFactor >= 1.3, "Again 应降低 EaseFactor 但不低于 1.3");

            var dueCard = card.Copy();
            dueCard.NextReviewUtc = now.AddMinutes(-10);
            var exactDueCard = card.Copy();
            exactDueCard.NextReviewUtc = now;
            var futureCard = card.Copy();
            futureCard.NextReviewUtc = now.AddMinutes(5);

            var due = LearningCenterManager.GetDueFlashcards([futureCard, exactDueCard, dueCard], now);
            Assert(due.Count == 2, "GetDueFlashcards 应仅返回到期闪卡");
            Assert(due[0].Id == dueCard.Id && due[1].Id == exactDueCard.Id, "GetDueFlashcards 应按到期时间升序排列");
        });

        test("G3 BuildStudyPrompt modes, safe truncation, and ExportTrackToMarkdown", () =>
        {
            var socratic = LearningCenterManager.BuildStudyPrompt("所有权机制", "Socratic");
            var guided = LearningCenterManager.BuildStudyPrompt("所有权机制", "Guided");
            var quiz = LearningCenterManager.BuildStudyPrompt("所有权机制", "Quiz");

            Assert(socratic.Contains("苏格拉底", StringComparison.Ordinal) && socratic.Contains("提问", StringComparison.Ordinal), "Socratic 模式提示词内容不正确");
            Assert(guided.Contains("分步引导", StringComparison.Ordinal) && guided.Contains("阶段性", StringComparison.Ordinal), "Guided 模式提示词内容不正确");
            Assert(quiz.Contains("互动测验", StringComparison.Ordinal) && quiz.Contains("测验题", StringComparison.Ordinal), "Quiz 模式提示词内容不正确");

            var longContext = new string('码', 4500);
            var promptWithContext = LearningCenterManager.BuildStudyPrompt("内存管理", "Guided", longContext);
            Assert(promptWithContext.Contains("参考上下文", StringComparison.Ordinal), "提示词应包含参考上下文节");
            Assert(promptWithContext.Contains("已安全截断", StringComparison.Ordinal), "超长上下文应提示已安全截断");

            var marker = "## 参考上下文" + Environment.NewLine;
            var idx = promptWithContext.IndexOf(marker, StringComparison.Ordinal);
            Assert(idx >= 0, "提示词应包含参考上下文标记");
            var afterMarker = promptWithContext[(idx + marker.Length)..];
            var snippetLine = afterMarker.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)[0];
            Assert(snippetLine.Length <= LearningCenterManager.MaxContextSnippetChars, "截断后的上下文片段不得超过 4000 字符");

            var surrogateBoundary = new string('a', 3999) + "🚀" + "tail";
            var surrogatePrompt = LearningCenterManager.BuildStudyPrompt("编码安全", "Quiz", surrogateBoundary);
            var sIdx = surrogatePrompt.IndexOf(marker, StringComparison.Ordinal);
            var sLine = surrogatePrompt[(sIdx + marker.Length)..].Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)[0];
            Assert(sLine.Length == 3999 && !char.IsHighSurrogate(sLine[^1]), "截断不得拆断 UTF-16 代理对");

            var track = new LearningTrack
            {
                Topic = "并发数据结构",
                TargetStack = ".NET 8",
                CreatedAtUtc = new DateTimeOffset(2026, 12, 3, 8, 30, 0, TimeSpan.Zero),
                Chapters =
                [
                    new LearningChapter
                    {
                        Title = "Channel<T> 基础",
                        Objectives = ["理解有界通道背压"],
                        Completed = true,
                        Notes = "SingleReader/SingleWriter 可减少锁竞争。"
                    }
                ]
            };
            var cards = new[]
            {
                new LearningFlashcard
                {
                    Topic = "并发数据结构",
                    Question = "BoundedChannelFullMode.Wait 的作用？",
                    Answer = "通道满时异步等待消费者腾出空间，实现背压。",
                    IntervalDays = 3,
                    EaseFactor = 2.5,
                    Repetitions = 2,
                    NextReviewUtc = new DateTimeOffset(2026, 12, 6, 8, 30, 0, TimeSpan.Zero)
                }
            };

            var markdown = LearningCenterManager.ExportTrackToMarkdown(track, cards);
            Assert(markdown.Contains("# 并发数据结构", StringComparison.Ordinal), "Markdown 应包含主题标题");
            Assert(markdown.Contains("### [x] Channel<T> 基础", StringComparison.Ordinal), "Markdown 应包含已完成章节标记");
            Assert(markdown.Contains("BoundedChannelFullMode.Wait 的作用？", StringComparison.Ordinal), "Markdown 应包含闪卡问题");
            Assert(markdown.Contains("2026-12-06 08:30:00", StringComparison.Ordinal), "Markdown 应包含下次复习时间");
        });

        test("G4 LearningDeckStore persists and reloads flashcards and tracks", () =>
        {
            var tempFile = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-deck-" + Guid.NewGuid().ToString("N"), "deck.json");
            try
            {
                var state = LearningDeckStore.LoadOrCreateDefault(tempFile);
                Assert(state.Flashcards.Count >= 4 && state.Tracks.Count >= 2, "默认学习库应包含预设闪卡与学习路线");
                state.Flashcards.Add(new LearningFlashcard { Topic = "OMP", Question = "Q?", Answer = "A!" });
                state.TotalReviews = 5;
                LearningDeckStore.Save(state, tempFile);

                var reloaded = LearningDeckStore.LoadOrCreateDefault(tempFile);
                Assert(reloaded.TotalReviews == 5 && reloaded.Flashcards.Any(c => c.Topic == "OMP"), "学习库持久化重读失败");
            }
            finally
            {
                var dir = Path.GetDirectoryName(tempFile)!;
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
        });
    }
}
