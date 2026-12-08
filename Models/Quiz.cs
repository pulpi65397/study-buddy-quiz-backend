using System.ComponentModel.DataAnnotations;

namespace study_buddy_quiz.Models;

public class Quiz
{
    public Guid Id { get; set; }

    [Required]
    public string Title { get; set; } = string.Empty;

    [Required]
    public string SourceType { get; set; } = string.Empty;

    public string? SourceText { get; set; }

    public string? SourceUrl { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public string? UserId { get; set; }

    public List<Question> Questions { get; set; } = new();
}

public class Question
{
    public Guid Id { get; set; }

    public Guid QuizId { get; set; }

    [Required]
    public string Text { get; set; } = string.Empty;

    [Required]
    public QuestionType Type { get; set; }

    public List<string> Options { get; set; } = new();

    public string CorrectAnswer { get; set; } = string.Empty;

    public string? Explanation { get; set; }

    public bool? IsApproved { get; set; }

    public Quiz Quiz { get; set; } = null!;
}

public enum QuestionType
{
    MultipleChoice,
    TrueFalse,
    Open,
    FillBlank
}

public class QuizSession
{
    public Guid Id { get; set; }
    public Guid QuizId { get; set; }
    public string Pin { get; set; } = string.Empty;
    public QuizSessionMode Mode { get; set; }
    public QuizSessionStatus Status { get; set; } = QuizSessionStatus.Waiting;
    public int CurrentQuestionIndex { get; set; }
    public string? HostUserId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public Quiz Quiz { get; set; } = null!;
    public List<QuizParticipant> Participants { get; set; } = new();
}

public class QuizParticipant
{
    public Guid Id { get; set; }
    public Guid SessionId { get; set; }
    public string Nickname { get; set; } = string.Empty;
    public int Score { get; set; }
    public DateTime JoinedAt { get; set; } = DateTime.UtcNow;
    public QuizSession Session { get; set; } = null!;
    public List<QuizAnswer> Answers { get; set; } = new();
}

public class QuizAnswer
{
    public Guid Id { get; set; }
    public Guid ParticipantId { get; set; }
    public Guid QuestionId { get; set; }
    public string Answer { get; set; } = string.Empty;
    public bool IsCorrect { get; set; }
    public DateTime AnsweredAt { get; set; } = DateTime.UtcNow;
    public QuizParticipant Participant { get; set; } = null!;
}

public enum QuizSessionMode
{
    Live,
    Async
}

public enum QuizSessionStatus
{
    Waiting,
    Running,
    Finished
}
