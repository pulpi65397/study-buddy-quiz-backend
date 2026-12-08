using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using study_buddy_quiz.Data;
using study_buddy_quiz.Dtos;
using study_buddy_quiz.Models;

namespace study_buddy_quiz.Controllers;

[ApiController]
[Route("api/sessions")]
public class SessionController : ControllerBase
{
    private readonly ApplicationDbContext _context;

    public SessionController(ApplicationDbContext context)
    {
        _context = context;
    }

    [HttpPost]
    public async Task<ActionResult<object>> Create([FromBody] CreateSessionRequest request)
    {
        var quiz = await _context.Quizzes.Include(x => x.Questions).FirstOrDefaultAsync(x => x.Id == request.QuizId);
        if (quiz is null)
        {
            return NotFound(new { message = "Quiz nie został znaleziony." });
        }

        var session = new QuizSession
        {
            Id = Guid.NewGuid(),
            QuizId = quiz.Id,
            Pin = GeneratePin(),
            Mode = request.Mode,
            Status = QuizSessionStatus.Waiting
        };

        _context.QuizSessions.Add(session);
        await _context.SaveChangesAsync();

        return Ok(new
        {
            session.Id,
            session.Pin,
            session.Mode,
            session.Status,
            questionCount = quiz.Questions.Count,
        });
    }

    [HttpPost("join/{pin}")]
    public async Task<ActionResult<object>> Join(string pin, [FromBody] JoinSessionRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Nickname))
        {
            return BadRequest(new { message = "Nick jest wymagany." });
        }

        var session = await _context.QuizSessions.FirstOrDefaultAsync(x => x.Pin == pin);
        if (session is null)
        {
            return NotFound(new { message = "Sesja o podanym PIN-ie nie została znaleziona." });
        }

        var participant = new QuizParticipant
        {
            Id = Guid.NewGuid(),
            SessionId = session.Id,
            Nickname = request.Nickname.Trim()
        };

        _context.QuizParticipants.Add(participant);
        await _context.SaveChangesAsync();

        return Ok(new { participantId = participant.Id, participant.Nickname, sessionId = session.Id, session.Status });
    }

    [HttpGet("{sessionId:guid}/participants")]
    public async Task<ActionResult<object>> GetParticipants(Guid sessionId)
    {
        var session = await _context.QuizSessions
            .Include(x => x.Participants)
            .FirstOrDefaultAsync(x => x.Id == sessionId);

        if (session is null)
        {
            return NotFound(new { message = "Sesja nie została znaleziona." });
        }

        return Ok(session.Participants.OrderByDescending(x => x.Score).Select(x => new
        {
            x.Id,
            x.Nickname,
            x.Score,
            x.JoinedAt
        }));
    }

    [HttpPatch("{sessionId:guid}/control")]
    public async Task<ActionResult<object>> Control(Guid sessionId, [FromBody] SessionActionRequest request)
    {
        var session = await _context.QuizSessions.Include(x => x.Quiz).FirstOrDefaultAsync(x => x.Id == sessionId);
        if (session is null)
        {
            return NotFound(new { message = "Sesja nie została znaleziona." });
        }

        var questionCount = await _context.Questions.CountAsync(x => x.QuizId == session.QuizId);

        switch (request.Action.ToLowerInvariant())
        {
            case "start":
                session.Status = QuizSessionStatus.Running;
                session.CurrentQuestionIndex = 0;
                break;
            case "next":
                if (session.CurrentQuestionIndex + 1 < questionCount)
                {
                    session.CurrentQuestionIndex++;
                }
                else
                {
                    session.Status = QuizSessionStatus.Finished;
                }
                break;
            case "stop":
                session.Status = QuizSessionStatus.Finished;
                break;
            default:
                return BadRequest(new { message = "Nieznana akcja." });
        }

        await _context.SaveChangesAsync();
        return await GetSessionState(sessionId);
    }

    [HttpGet("{sessionId:guid}")]
    public async Task<ActionResult<object>> GetState(Guid sessionId)
    {
        return await GetSessionState(sessionId);
    }

    [HttpPost("{sessionId:guid}/participants/{participantId:guid}/answer")]
    public async Task<ActionResult<object>> SubmitAnswer(Guid sessionId, Guid participantId, [FromBody] SubmitAnswerRequest request)
    {
        var session = await _context.QuizSessions.FirstOrDefaultAsync(x => x.Id == sessionId);
        if (session is null)
        {
            return NotFound(new { message = "Sesja nie została znaleziona." });
        }

        var participant = await _context.QuizParticipants.FirstOrDefaultAsync(x => x.Id == participantId && x.SessionId == sessionId);
        if (participant is null)
        {
            return NotFound(new { message = "Uczestnik nie został znaleziony." });
        }

        var questions = await _context.Questions
            .Where(x => x.QuizId == session.QuizId)
            .OrderBy(x => x.Id)
            .ToListAsync();

        if (session.CurrentQuestionIndex < 0 || session.CurrentQuestionIndex >= questions.Count)
        {
            return BadRequest(new { message = "Brak aktywnego pytania." });
        }

        var question = questions[session.CurrentQuestionIndex];
        if (question.Id != request.QuestionId)
        {
            return BadRequest(new { message = "Odpowiedź dotyczy nieaktualnego pytania." });
        }

        var alreadyAnswered = await _context.QuizAnswers.AnyAsync(x => x.ParticipantId == participantId && x.QuestionId == question.Id);
        if (alreadyAnswered)
        {
            return BadRequest(new { message = "Na to pytanie już udzielono odpowiedzi." });
        }

        var isCorrect = string.Equals(request.Answer.Trim(), question.CorrectAnswer.Trim(), StringComparison.OrdinalIgnoreCase);
        var answer = new QuizAnswer
        {
            Id = Guid.NewGuid(),
            ParticipantId = participantId,
            QuestionId = question.Id,
            Answer = request.Answer.Trim(),
            IsCorrect = isCorrect
        };

        _context.QuizAnswers.Add(answer);
        if (isCorrect)
        {
            participant.Score++;
        }

        await _context.SaveChangesAsync();
        return Ok(new { isCorrect, correctAnswer = question.CorrectAnswer, score = participant.Score });
    }

    [HttpGet("join/{pin}")]
    public async Task<ActionResult<object>> JoinByPin(string pin)
    {
        var session = await _context.QuizSessions.FirstOrDefaultAsync(x => x.Pin == pin);
        if (session is null)
        {
            return NotFound(new { message = "Sesja o podanym PIN-ie nie została znaleziona." });
        }

        return Ok(new { session.Id, session.Pin, session.Mode, session.Status });
    }

    private async Task<ActionResult<object>> GetSessionState(Guid sessionId)
    {
        var session = await _context.QuizSessions
            .Include(x => x.Participants)
            .FirstOrDefaultAsync(x => x.Id == sessionId);

        if (session is null)
        {
            return NotFound(new { message = "Sesja nie została znaleziona." });
        }

        var questions = await _context.Questions
            .Where(x => x.QuizId == session.QuizId)
            .OrderBy(x => x.Id)
            .ToListAsync();

        object? currentQuestion = null;
        if (session.Status == QuizSessionStatus.Running && session.CurrentQuestionIndex >= 0 && session.CurrentQuestionIndex < questions.Count)
        {
            var question = questions[session.CurrentQuestionIndex];
            currentQuestion = new
            {
                question.Id,
                question.Text,
                question.Type,
                question.Options,
                question.Explanation,
                index = session.CurrentQuestionIndex,
                total = questions.Count
            };
        }

        var ranking = session.Participants
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.JoinedAt)
            .Select(x => new { x.Id, x.Nickname, x.Score })
            .ToList();

        return new
        {
            session.Id,
            session.Pin,
            session.Mode,
            session.Status,
            session.CurrentQuestionIndex,
            currentQuestion,
            ranking,
            finishedQuestions = session.Status == QuizSessionStatus.Finished
                ? questions.Select(x => new { x.Id, x.Text, x.CorrectAnswer, x.Explanation }).ToList()
                : null
        };
    }

    private static string GeneratePin()
    {
        return Random.Shared.Next(100000, 1000000).ToString();
    }
}
