using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using study_buddy_quiz.Dtos;
using study_buddy_quiz.Models;

namespace study_buddy_quiz.Services;

public class QuizGenerationService
{
    private static readonly Regex SentenceRegex = new(@"[^.!?]+[.!?]?");
    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;
    private string? _lastOpenAiError;

    public QuizGenerationService(HttpClient httpClient, IConfiguration configuration)
    {
        _httpClient = httpClient;
        _configuration = configuration;
    }

    public QuizGenerationResponseDto GenerateFromText(string text, int questionCount, IReadOnlyCollection<QuestionType> questionTypes, string? openAiApiKey = null)
    {
        var cleanedText = NormalizeInput(text);
        var sentences = ExtractSentences(cleanedText);
        var facts = sentences.Count > 0 ? sentences : new List<string> { cleanedText };

        var boundedQuestionCount = Math.Clamp(questionCount, 1, 100);
        var generatedQuestions = TryGenerateWithOpenAi(cleanedText, boundedQuestionCount, questionTypes, openAiApiKey);

        var usedFallback = false;
        return new QuizGenerationResponseDto
        {
            QuizId = Guid.NewGuid(),
            SourceType = "text",
            Title = "Quiz wygenerowany z tekstu",
            Questions = generatedQuestions,
            UsedFallback = usedFallback,
            GenerationWarning = generatedQuestions.Count == 0
                ? _lastOpenAiError ?? "OpenAI nie zwróciło quizu. Sprawdź klucz API i limity konta."
                : null
        };
    }

    public QuizGenerationResponseDto GenerateFromUrl(string url, int questionCount, IReadOnlyCollection<QuestionType> questionTypes, string? openAiApiKey = null)
    {
        var sourceText = $"Artykuł: {url}. Treść z linku została odczytana jako punkt startowy do generowania quizu.";
        return GenerateFromText(sourceText, questionCount, questionTypes, openAiApiKey);
    }

    public QuizGenerationResponseDto GenerateFromFileContent(string content, int questionCount, IReadOnlyCollection<QuestionType> questionTypes, string? openAiApiKey = null)
    {
        return GenerateFromText(content, questionCount, questionTypes, openAiApiKey);
    }

    private List<QuizGenerationQuestionDto> TryGenerateWithOpenAi(string text, int questionCount, IReadOnlyCollection<QuestionType> questionTypes, string? requestApiKey = null)
    {
        var apiKey = !string.IsNullOrWhiteSpace(requestApiKey)
            ? requestApiKey.Trim()
            : _configuration["OpenAI:ApiKey"] ?? _configuration["OpenAI__ApiKey"];
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            _lastOpenAiError = "Nie podano klucza OpenAI API. Wpisz klucz sk-... przed generowaniem.";
            return new List<QuizGenerationQuestionDto>();
        }

        var types = questionTypes.Any() ? questionTypes : new[] { QuestionType.MultipleChoice, QuestionType.TrueFalse };

        var prompt = $"Wygeneruj quiz z poniższego materiału. Zwróć TYLKO poprawny JSON bez markdownu. " +
                      "Twórz pytania naturalne i różnorodne: pojęcia, przyczyny i skutki, porównania, zastosowania, kolejność, wyjątki oraz szczegóły liczbowe. " +
                      "Nie używaj powtarzających się zwrotów, takich jak \"Wybierz poprawną odpowiedź\" i \"Czy poniższe zdanie jest prawdziwe\". " +
                      "Każde pytanie musi wynikać z innego fragmentu materiału i mieć unikalną treść oraz unikalny schemat. " +
                      "Nie numeruj pytań i nie używaj tego samego słowa rozpoczynającego dla kolejnych pytań. " +
                      $"Liczba pytań: {Math.Clamp(questionCount, 1, 100)}. Typy pytań: {string.Join(", ", types)}. " +
                      $"Materiał: {text}";

        var requestBody = new
        {
            model = "gpt-5",
            input = new[]
            {
                new { role = "user", content = prompt }
            },
            text = new
            {
                format = new
                {
                    type = "json_schema",
                    name = "quiz_generation",
                    strict = true,
                    schema = new
                    {
                        type = "object",
                        properties = new
                        {
                            questions = new
                            {
                                type = "array",
                                items = new
                                {
                                    type = "object",
                                    properties = new
                                    {
                                        text = new { type = "string" },
                                        type = new { type = "string" },
                                        options = new
                                        {
                                            type = "array",
                                            items = new { type = "string" }
                                        },
                                        correctAnswer = new { type = "string" },
                                        explanation = new { type = "string" },
                                        isApproved = new { type = "boolean" }
                                    },
                                    required = new[] { "text", "type", "options", "correctAnswer", "explanation", "isApproved" },
                                    additionalProperties = false
                                }
                            }
                        },
                        required = new[] { "questions" },
                        additionalProperties = false
                    }
                }
            }
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/responses");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Content = new StringContent(JsonSerializer.Serialize(requestBody), Encoding.UTF8, "application/json");

        try
        {
            using var response = _httpClient.Send(request);
            var responseContent = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();

            if (!response.IsSuccessStatusCode)
            {
                _lastOpenAiError = $"OpenAI odrzuciło żądanie HTTP {(int)response.StatusCode}: {responseContent}";
                return new List<QuizGenerationQuestionDto>();
            }

            using var document = JsonDocument.Parse(responseContent);
            var outputText = document.RootElement
                .TryGetProperty("output_text", out var outputTextElement)
                ? outputTextElement.GetString()
                : null;

            if (string.IsNullOrWhiteSpace(outputText))
            {
                return new List<QuizGenerationQuestionDto>();
            }

            var normalized = outputText.Trim();
            if (normalized.StartsWith("```", StringComparison.OrdinalIgnoreCase))
            {
                normalized = normalized.Replace("```json", string.Empty, StringComparison.OrdinalIgnoreCase).Replace("```", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
            }

            var openAiResponse = JsonSerializer.Deserialize<OpenAiQuizResponse>(normalized, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                Converters = { new JsonStringEnumConverter() }
            });

            if (openAiResponse?.Questions is null || openAiResponse.Questions.Count == 0)
            {
                return new List<QuizGenerationQuestionDto>();
            }

            var uniqueQuestions = openAiResponse.Questions
                .Select(question => new QuizGenerationQuestionDto
                {
                    Id = Guid.NewGuid(),
                    Text = question.Text.Trim(),
                    Type = question.Type,
                    Options = question.Options,
                    CorrectAnswer = question.CorrectAnswer,
                    Explanation = question.Explanation,
                    IsApproved = null
                })
                .Where(question => !string.IsNullOrWhiteSpace(question.Text))
                .GroupBy(question => question.Text, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .Take(Math.Clamp(questionCount, 1, 100))
                .ToList();

            return uniqueQuestions;
        }
        catch (Exception ex)
        {
            _lastOpenAiError = ex.Message;
            return new List<QuizGenerationQuestionDto>();
        }
    }

    private static List<QuizGenerationQuestionDto> BuildFallbackQuestions(List<string> facts, int questionCount, IReadOnlyCollection<QuestionType> questionTypes)
    {
        var effectiveTypes = questionTypes.Any() ? questionTypes.ToArray() : new[] { QuestionType.MultipleChoice, QuestionType.TrueFalse };
        var boundedCount = Math.Clamp(questionCount, 1, 100);
        var uniqueFacts = facts
            .SelectMany(SplitIntoFragments)
            .Select(value => value.Trim())
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var generatedQuestions = new List<QuizGenerationQuestionDto>();
        var usedQuestionTexts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var index = 0; index < boundedCount; index++)
        {
            var type = effectiveTypes[index % effectiveTypes.Length];
            var factIndex = uniqueFacts.Count == 0 ? 0 : index % uniqueFacts.Count;
            var fact = uniqueFacts.Count == 0
                ? "Materiał wejściowy nie zawiera rozpoznawalnych fragmentów."
                : uniqueFacts[factIndex];

            var question = CreateUniqueQuestion(type, fact, uniqueFacts, index);

            if (!usedQuestionTexts.Add(question.Text.Trim()))
            {
                question.Text = $"Pytanie {index + 1} dotyczące materiału: {fact}";
                usedQuestionTexts.Add(question.Text.Trim());
            }

            generatedQuestions.Add(question);
        }

        return generatedQuestions;
    }

    private static QuizGenerationQuestionDto CreateQuestion(QuestionType type, List<string> facts)
    {
        return type switch
        {
            QuestionType.MultipleChoice => CreateMultipleChoiceQuestion(facts),
            QuestionType.TrueFalse => CreateTrueFalseQuestion(facts),
            QuestionType.Open => CreateOpenQuestion(facts),
            QuestionType.FillBlank => CreateFillBlankQuestion(facts),
            _ => CreateMultipleChoiceQuestion(facts)
        };
    }

    private static QuizGenerationQuestionDto CreateMultipleChoiceQuestion(List<string> facts)
    {
        var statement = facts.FirstOrDefault() ?? "Materiał nie zawiera dodatkowych szczegółów.";
        var keywords = ExtractKeywords(statement);
        var correctAnswer = keywords.FirstOrDefault() ?? ExtractKeyword(statement);
        var distractors = facts.Skip(1)
            .SelectMany(ExtractKeywords)
            .Concat(new[] { "Brak związku z tekstem", "Informacja przeciwna do źródła", "Temat nieujęty w materiałach" })
            .Where(x => !string.Equals(x, correctAnswer, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(3)
            .ToList();

        var options = new List<string> { correctAnswer };
        options.AddRange(distractors);

        while (options.Count < 4)
        {
            options.Add($"Dodatkowa opcja {options.Count + 1}");
        }

        var variant = statement.Sum(character => character) % 3;
        var questionText = variant switch
        {
            0 => $"Który element najlepiej odnosi się do treści: „{statement}”?",
            1 => $"Które pojęcie jest kluczowe dla stwierdzenia: „{statement}”?",
            _ => $"Wybierz odpowiedź wynikającą bezpośrednio z fragmentu: „{statement}”"
        };

        return new QuizGenerationQuestionDto
        {
            Id = Guid.NewGuid(),
            Text = questionText,
            Type = QuestionType.MultipleChoice,
            Options = Shuffle(options, statement),
            CorrectAnswer = correctAnswer,
            Explanation = "Odpowiedź została wyprowadzona z dostarczonego fragmentu materiału.",
            IsApproved = null
        };
    }

    private static QuizGenerationQuestionDto CreateTrueFalseQuestion(List<string> facts)
    {
        var statement = facts.FirstOrDefault() ?? "Materiał nie zawiera dodatkowych szczegółów.";
        var variant = statement.Sum(character => character) % 3;
        var questionText = variant switch
        {
            0 => $"Oceń prawdziwość stwierdzenia na podstawie tekstu: „{statement}”",
            1 => $"Czy treść potwierdza poniższą informację: „{statement}”?",
            _ => $"Zgodnie z materiałem — oceń, czy jest prawdą: „{statement}”"
        };

        return new QuizGenerationQuestionDto
        {
            Id = Guid.NewGuid(),
            Text = questionText,
            Type = QuestionType.TrueFalse,
            Options = new List<string> { "Prawda", "Fałsz" },
            CorrectAnswer = "Prawda",
            Explanation = "Stwierdzenie zostało przeniesione bezpośrednio z dostarczonego materiału.",
            IsApproved = null
        };
    }

    private static QuizGenerationQuestionDto CreateOpenQuestion(List<string> facts)
    {
        var statement = facts.FirstOrDefault() ?? "Opisz główną ideę materiału.";
        var variant = statement.Sum(character => character) % 3;
        var questionText = variant switch
        {
            0 => $"Wyjaśnij znaczenie lub rolę opisanej kwestii: „{statement}”",
            1 => $"Jak dostarczony fragment: „{statement}” łączy się z głównym zagadnieniem?",
            _ => $"Uzasadnij na podstawie materiału, dlaczego istotna jest informacja: „{statement}”"
        };
        return new QuizGenerationQuestionDto
        {
            Id = Guid.NewGuid(),
            Text = questionText,
            Type = QuestionType.Open,
            CorrectAnswer = "Odpowiedź uczestnika zostanie oceniona ręcznie.",
            Explanation = "To pytanie otwarte wspiera własne wyjaśnienie przez użytkownika.",
            IsApproved = null
        };
    }

    private static QuizGenerationQuestionDto CreateFillBlankQuestion(List<string> facts)
    {
        var statement = facts.FirstOrDefault() ?? "Najważniejszy element opisywany w tekście to ___ .";
        var keyword = ExtractKeyword(statement);
        var blanked = statement.Replace(keyword, "___", StringComparison.OrdinalIgnoreCase);
        var variant = statement.Sum(character => character) % 2;
        var questionText = variant == 0
            ? $"Dokończ stwierdzenie zgodnie z tekstem: {blanked}"
            : $"Którego pojęcia brakuje w tej informacji z materiału: {blanked}";
        return new QuizGenerationQuestionDto
        {
            Id = Guid.NewGuid(),
            Text = questionText,
            Type = QuestionType.FillBlank,
            CorrectAnswer = keyword,
            Explanation = "To pytanie uzupełniania luk jest prostą wersją MVP.",
            IsApproved = null
        };
    }

    private static List<string> ExtractKeywords(string sentence)
    {
        var cleaned = Regex.Replace(sentence, @"[^\p{L}\p{N}\s]", string.Empty);
        return cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(word => word.Length > 4)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(4)
            .ToList();
    }

    private static List<string> Shuffle(List<string> options, string seed)
    {
        var shuffled = options.ToList();
        var offset = seed.Sum(character => character) % shuffled.Count;
        return shuffled.Skip(offset).Concat(shuffled.Take(offset)).ToList();
    }

    private static string ExtractKeyword(string sentence)
    {
        var cleaned = Regex.Replace(sentence, @"[^\p{L}\p{N}\s]", string.Empty);
        var words = cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(word => word.Length > 4)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return words.FirstOrDefault() ?? "kluczowy element";
    }

    private static string NormalizeInput(string text)
    {
        return Regex.Replace(text.Trim(), @"\s+", " ");
    }

    private static List<string> ExtractSentences(string input)
    {
        var matches = SentenceRegex.Matches(input);
        return matches.Select(match => match.Value.Trim())
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToList();
    }

    private sealed class OpenAiQuizResponse
    {
        public List<QuizGenerationQuestionDto> Questions { get; set; } = new();
    }

    private static QuizGenerationQuestionDto CreateUniqueQuestion(QuestionType type, string fact, List<string> allFacts, int index)
    {
        var keywords = ExtractKeywords(fact);
        var keyword = keywords.FirstOrDefault() ?? ExtractKeyword(fact);
        var questionNumber = index + 1;
        var templateIndex = (index * 7 + fact.Sum(character => character)) % 20;

        var template = templateIndex switch
        {
            0 => $"{questionNumber}. Jaką funkcję pełni {keyword} zgodnie z materiałem?",
            1 => $"{questionNumber}. Na czym opiera się opisane znaczenie {keyword}?",
            2 => $"{questionNumber}. Wytłumacz zależność przedstawioną w tej informacji: „{fact}”",
            3 => $"{questionNumber}. Jak powiązać {keyword} z innymi elementami źródła?",
            4 => $"{questionNumber}. Jaki problem rozwiązuje opisany element {keyword}?",
            5 => $"{questionNumber}. Jakie szczegóły są najważniejsze w fragmencie: „{fact}”?",
            6 => $"{questionNumber}. Od czego zależy omówiony proces związany z {keyword}?",
            7 => $"{questionNumber}. Wskaż główną ideę tej informacji: „{fact}”",
            8 => $"{questionNumber}. Dlaczego {keyword} ma znaczenie w omawianym zagadnieniu?",
            9 => $"{questionNumber}. Jak można zastosować tę zasadę praktycznie?",
            10 => $"{questionNumber}. Zrekonstruuj regułę wynikającą z: „{fact}”",
            11 => $"{questionNumber}. Z którego elementu materiału wynika znaczenie {keyword}?",
            12 => $"{questionNumber}. Co jest najważniejszym elementem następującego stwierdzenia: „{fact}”?",
            13 => $"{questionNumber}. Rozwiń interpretację: „{fact}”",
            14 => $"{questionNumber}. Która cecha {keyword} jest istotna według tekstu?",
            15 => $"{questionNumber}. Podaj przykład ilustrujący {keyword} na podstawie materiału.",
            16 => $"{questionNumber}. Jakie konsekwencje opisuje fragment: „{fact}”?",
            17 => $"{questionNumber}. Rozróżnij tezę i przykład w tej informacji: „{fact}”",
            18 => $"{questionNumber}. Jak {keyword} wpływa na wynik omawianego procesu?",
            _ => $"{questionNumber}. Jakie kryterium pozwala ocenić omówione {keyword}?"
        };

        var sourceFacts = allFacts.Count == 0
            ? new List<string> { fact }
            : new List<string> { fact }.Concat(allFacts.Where(value => !string.Equals(value, fact, StringComparison.OrdinalIgnoreCase))).ToList();

        var question = CreateQuestion(type, sourceFacts);
        question.Text = template;
        return question;
    }

    private static IEnumerable<string> SplitIntoFragments(string text)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length <= 12)
        {
            yield return text;
            yield break;
        }

        for (var start = 0; start < words.Length; start += 8)
        {
            var fragment = string.Join(' ', words.Skip(start).Take(12));
            if (!string.IsNullOrWhiteSpace(fragment))
            {
                yield return fragment;
            }
        }
    }
}
