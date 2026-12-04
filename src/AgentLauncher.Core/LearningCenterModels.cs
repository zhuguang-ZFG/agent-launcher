namespace AgentLauncher.Core;

public enum LearningReviewGrade
{
    Again = 0,
    Hard = 1,
    Good = 2,
    Easy = 3
}

public sealed class LearningChapter
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = "";
    public List<string> Objectives { get; set; } = [];
    public bool Completed { get; set; }
    public string Notes { get; set; } = "";

    public LearningChapter Copy() => new()
    {
        Id = Id,
        Title = Title,
        Objectives = [.. Objectives ?? []],
        Completed = Completed,
        Notes = Notes
    };

    public void Validate()
    {
        if (Id == Guid.Empty)
            throw new InvalidDataException("学习章节标识无效。");
        if (string.IsNullOrWhiteSpace(Title) || Title.Length > 200 || Title.Contains('\0'))
            throw new InvalidDataException("学习章节标题无效。");
        if (Objectives is null || Objectives.Count > 100
            || Objectives.Any(objective => string.IsNullOrWhiteSpace(objective) || objective.Length > 500 || objective.Contains('\0')))
            throw new InvalidDataException("学习章节目标无效。");
        if (Notes is null || Notes.Length > 65536 || Notes.Contains('\0'))
            throw new InvalidDataException("学习章节笔记无效。");
    }
}

public sealed class LearningTrack
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Topic { get; set; } = "";
    public string TargetStack { get; set; } = "";
    public List<LearningChapter> Chapters { get; set; } = [];
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public LearningTrack Copy() => new()
    {
        Id = Id,
        Topic = Topic,
        TargetStack = TargetStack,
        Chapters = (Chapters ?? []).Select(chapter => chapter.Copy()).ToList(),
        CreatedAtUtc = CreatedAtUtc
    };

    public void Validate()
    {
        if (Id == Guid.Empty)
            throw new InvalidDataException("学习路线标识无效。");
        if (string.IsNullOrWhiteSpace(Topic) || Topic.Length > 200 || Topic.Contains('\0'))
            throw new InvalidDataException("学习主题无效。");
        if (TargetStack is null || TargetStack.Length > 200 || TargetStack.Contains('\0'))
            throw new InvalidDataException("目标技术栈无效。");
        if (Chapters is null || Chapters.Count > 200 || Chapters.Any(chapter => chapter is null))
            throw new InvalidDataException("学习章节列表无效。");
        if (Chapters.Select(chapter => chapter.Id).Distinct().Count() != Chapters.Count)
            throw new InvalidDataException("学习章节标识重复。");
        foreach (var chapter in Chapters)
            chapter.Validate();
    }
}

public sealed class LearningFlashcard
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Topic { get; set; } = "";
    public string Question { get; set; } = "";
    public string Answer { get; set; } = "";
    public int IntervalDays { get; set; }
    public double EaseFactor { get; set; } = 2.5;
    public int Repetitions { get; set; }
    public DateTimeOffset NextReviewUtc { get; set; } = DateTimeOffset.UtcNow;

    public LearningFlashcard Copy() => new()
    {
        Id = Id,
        Topic = Topic,
        Question = Question,
        Answer = Answer,
        IntervalDays = IntervalDays,
        EaseFactor = EaseFactor,
        Repetitions = Repetitions,
        NextReviewUtc = NextReviewUtc
    };

    public void Validate()
    {
        if (Id == Guid.Empty)
            throw new InvalidDataException("闪卡标识无效。");
        if (string.IsNullOrWhiteSpace(Topic) || Topic.Length > 200 || Topic.Contains('\0'))
            throw new InvalidDataException("闪卡主题无效。");
        if (string.IsNullOrWhiteSpace(Question) || Question.Length > 8000 || Question.Contains('\0'))
            throw new InvalidDataException("闪卡问题无效。");
        if (string.IsNullOrWhiteSpace(Answer) || Answer.Length > 16000 || Answer.Contains('\0'))
            throw new InvalidDataException("闪卡答案无效。");
        if (IntervalDays is < 0 or > 36500)
            throw new InvalidDataException("复习间隔天数无效。");
        if (double.IsNaN(EaseFactor) || double.IsInfinity(EaseFactor) || EaseFactor is < 1.3 or > 5.0)
            throw new InvalidDataException("难度系数无效，应在 1.3 至 5.0 之间。");
        if (Repetitions < 0)
            throw new InvalidDataException("重复次数无效。");
    }
}
