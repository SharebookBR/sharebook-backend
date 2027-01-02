using ShareBook.Domain;
using ShareBook.Domain.Enums;
using ShareBook.Helper.Extensions;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ShareBook.Service;

public static class BookRecommendationRanker
{
    private static readonly HashSet<string> StopWords = new HashSet<string>(StringComparer.Ordinal)
    {
        "a", "ao", "aos", "as", "com", "como", "da", "das", "de", "do", "dos",
        "e", "ela", "ele", "em", "entre", "era", "essa", "esse", "esta", "este",
        "foi", "mais", "mas", "na", "nas", "no", "nos", "o", "os", "ou", "para",
        "pela", "pelas", "pelo", "pelos", "por", "que", "se", "sem", "seu", "sua",
        "um", "uma", "uns", "umas"
    };

    public static IReadOnlyList<Book> Rank(
        Book source,
        IEnumerable<Book> candidates,
        int limit = 6,
        DateOnly? today = null)
        => RankCore(source, candidates, limit, today, requireEmailAffinity: false);

    internal static IReadOnlyList<Book> RankForRequestEmail(Book source, IEnumerable<Book> candidates, int limit)
        => RankCore(
            source,
            candidates.Where(book => book.Type == BookType.Eletronic
                && book.Status == BookStatus.Available
                && !string.IsNullOrWhiteSpace(book.EBookPdfPath)
                && !string.IsNullOrWhiteSpace(book.Slug)),
            limit,
            today: null,
            requireEmailAffinity: true);

    private static IReadOnlyList<Book> RankCore(
        Book source, IEnumerable<Book> candidates, int limit, DateOnly? today, bool requireEmailAffinity)
    {
        if (source == null || candidates == null || limit <= 0)
            return Array.Empty<Book>();

        var candidateList = candidates
            .Where(book => book != null
                && book.Id != source.Id
                && (book.Status == BookStatus.Available || book.Status == BookStatus.Scheduled))
            .ToList();

        if (candidateList.Count == 0)
            return Array.Empty<Book>();

        // E-mail não é vitrine: categoria/autor sozinhos não bastam. A mesma obra é
        // elegível; as demais precisam de vocabulário em comum no título/sinopse
        // e de similaridade textual mínima, antes dos bônus e da diversificação.
        var allBooks = candidateList.Append(source).ToList();
        Func<Book, Dictionary<string, double>> buildVector = requireEmailAffinity
            ? BuildEmailAffinityVector
            : BuildRawVector;
        var rawVectors = allBooks.ToDictionary(book => book.Id, buildVector);
        var documentFrequency = BuildDocumentFrequency(rawVectors.Values);
        var documentCount = allBooks.Count;
        var sourceVector = ApplyInverseDocumentFrequency(rawVectors[source.Id], documentFrequency, documentCount);
        var sourceTitleTokens = Tokenize(source.Title).ToHashSet(StringComparer.Ordinal);
        var referenceDate = today ?? DateOnly.FromDateTime(DateTime.UtcNow);

        var ranked = candidateList
            .Select(book => (Book: book, Vector: ApplyInverseDocumentFrequency(rawVectors[book.Id], documentFrequency, documentCount)))
            .Where(item => !requireEmailAffinity
                || IsEquivalentWork(source, item.Book)
                || (sourceVector.Keys.Intersect(item.Vector.Keys, StringComparer.Ordinal).Take(2).Count() >= 2
                    && CosineSimilarity(sourceVector, item.Vector) >= MinimumEmailSimilarity(source, item.Book)))
            .Select(item => new RankedBook(
                item.Book,
                Score(source, item.Book, sourceVector, item.Vector, sourceTitleTokens, referenceDate)))
            .OrderByDescending(item => item.Score)
            .ThenByDescending(item => item.Book.CreationDate)
            .ThenBy(item => item.Book.Id)
            .ToList();

        return Diversify(ranked, Math.Min(limit, candidateList.Count));
    }

    private static double Score(
        Book source,
        Book candidate,
        IReadOnlyDictionary<string, double> sourceVector,
        IReadOnlyDictionary<string, double> candidateVector,
        HashSet<string> sourceTitleTokens,
        DateOnly today)
    {
        if (IsEquivalentWork(source, candidate))
        {
            // Uma cópia solicitável vem antes da que ainda está em pré-lançamento.
            // Entre pré-lançamentos equivalentes, a liberação mais próxima ganha.
            var equivalentAvailabilityScore = candidate.Status == BookStatus.Available ? 2000d : 1000d;
            return equivalentAvailabilityScore
                + CosineSimilarity(sourceVector, candidateVector)
                + ScheduledReleaseProximityBonus(candidate, today, 100d);
        }

        var score = CosineSimilarity(sourceVector, candidateVector) * 100d;

        if (SameText(source.Author, candidate.Author))
            score += 8d;

        if (source.CategoryId != Guid.Empty && source.CategoryId == candidate.CategoryId)
            score += 12d;

        var sourceParentId = source.Category?.ParentCategoryId;
        var candidateParentId = candidate.Category?.ParentCategoryId;
        if (sourceParentId.HasValue && sourceParentId == candidateParentId)
            score += 4d;

        var candidateTitleTokens = Tokenize(candidate.Title).ToHashSet(StringComparer.Ordinal);
        score += Containment(sourceTitleTokens, candidateTitleTokens) * 4d;

        if (source.Type == BookType.Printed && candidate.Type == BookType.Eletronic)
            score += 2d;

        // Fora da equivalência, lançamento próximo só desempata afinidades parecidas;
        // não deve fazer uma recomendação fraca ultrapassar uma realmente relevante.
        score += ScheduledReleaseProximityBonus(candidate, today, 3d);

        return score;
    }

    // Na mesma categoria o assunto já é próximo, então basta menos vocabulário em comum.
    private static double MinimumEmailSimilarity(Book source, Book candidate)
        => source.CategoryId != Guid.Empty && source.CategoryId == candidate.CategoryId ? 0.05d : 0.15d;

    private static double ScheduledReleaseProximityBonus(Book candidate, DateOnly today, double maximumBonus)
    {
        if (candidate.Status != BookStatus.Scheduled || !candidate.ReleaseDate.HasValue)
            return 0d;

        const int bonusWindowDays = 90;
        var daysUntilRelease = candidate.ReleaseDate.Value.DayNumber - today.DayNumber;
        if (daysUntilRelease <= 0)
            return maximumBonus;

        var remainingWeight = 1d - Math.Min(daysUntilRelease, bonusWindowDays) / (double)bonusWindowDays;
        return maximumBonus * remainingWeight;
    }

    private static IReadOnlyList<Book> Diversify(IReadOnlyList<RankedBook> ranked, int limit)
    {
        var selected = new List<Book>(limit);
        var deferred = new List<Book>();
        var authorCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var categoryCounts = new Dictionary<Guid, int>();

        foreach (var item in ranked)
        {
            var book = item.Book;
            var authorKey = Normalize(book.Author);
            authorCounts.TryGetValue(authorKey, out var authorCount);
            categoryCounts.TryGetValue(book.CategoryId, out var categoryCount);

            var duplicatesSelectedWork = selected.Any(existing => IsEquivalentWork(existing, book));
            var exceedsDiversityCap = selected.Count > 0 && (authorCount >= 2 || categoryCount >= 3);

            if (duplicatesSelectedWork || exceedsDiversityCap)
            {
                deferred.Add(book);
                continue;
            }

            Add(book, selected, authorCounts, categoryCounts);
            if (selected.Count == limit)
                return selected;
        }

        foreach (var book in deferred.Where(book => !selected.Any(existing => IsEquivalentWork(existing, book))))
        {
            Add(book, selected, authorCounts, categoryCounts);
            if (selected.Count == limit)
                break;
        }

        return selected;
    }

    private static void Add(
        Book book,
        ICollection<Book> selected,
        IDictionary<string, int> authorCounts,
        IDictionary<Guid, int> categoryCounts)
    {
        selected.Add(book);

        var authorKey = Normalize(book.Author);
        authorCounts[authorKey] = authorCounts.TryGetValue(authorKey, out var authorCount)
            ? authorCount + 1
            : 1;
        categoryCounts[book.CategoryId] = categoryCounts.TryGetValue(book.CategoryId, out var categoryCount)
            ? categoryCount + 1
            : 1;
    }

    private static bool IsEquivalentWork(Book first, Book second)
    {
        if (!SameText(first.Author, second.Author))
            return false;

        var firstTitle = Tokenize(first.Title).ToHashSet(StringComparer.Ordinal);
        var secondTitle = Tokenize(second.Title).ToHashSet(StringComparer.Ordinal);
        return Containment(firstTitle, secondTitle) >= 0.75d;
    }

    private static Dictionary<string, double> BuildEmailAffinityVector(Book book)
    {
        var vector = new Dictionary<string, double>(StringComparer.Ordinal);
        AddTokens(vector, book.Title, 1d);
        AddTokens(vector, BookRequestEmailRecommendations.PlainSynopsis(book.Synopsis), 2d);
        return vector;
    }

    private static Dictionary<string, double> BuildRawVector(Book book)
    {
        var vector = new Dictionary<string, double>(StringComparer.Ordinal);
        AddTokens(vector, book.Title, 1d);
        AddTokens(vector, book.Author, 0.25d);
        AddTokens(vector, book.Category?.Name, 1.5d);
        AddTokens(vector, book.Category?.ParentCategory?.Name, 0.75d);
        AddTokens(vector, book.Synopsis, 2d);
        return vector;
    }

    private static Dictionary<string, int> BuildDocumentFrequency(IEnumerable<Dictionary<string, double>> vectors)
    {
        var frequencies = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var vector in vectors)
        {
            foreach (var token in vector.Keys)
                frequencies[token] = frequencies.TryGetValue(token, out var count) ? count + 1 : 1;
        }

        return frequencies;
    }

    private static Dictionary<string, double> ApplyInverseDocumentFrequency(
        IReadOnlyDictionary<string, double> vector,
        IReadOnlyDictionary<string, int> documentFrequency,
        int documentCount)
    {
        return vector.ToDictionary(
            pair => pair.Key,
            pair => pair.Value * (Math.Log((documentCount + 1d) / (documentFrequency[pair.Key] + 1d)) + 1d),
            StringComparer.Ordinal);
    }

    private static double CosineSimilarity(
        IReadOnlyDictionary<string, double> first,
        IReadOnlyDictionary<string, double> second)
    {
        var dotProduct = first.Sum(pair => pair.Value * (second.TryGetValue(pair.Key, out var value) ? value : 0d));
        var firstMagnitude = Math.Sqrt(first.Values.Sum(value => value * value));
        var secondMagnitude = Math.Sqrt(second.Values.Sum(value => value * value));

        return firstMagnitude == 0d || secondMagnitude == 0d
            ? 0d
            : dotProduct / (firstMagnitude * secondMagnitude);
    }

    private static double Containment(IReadOnlyCollection<string> first, IReadOnlyCollection<string> second)
    {
        if (first.Count == 0 || second.Count == 0)
            return 0d;

        return first.Intersect(second, StringComparer.Ordinal).Count() / (double)Math.Min(first.Count, second.Count);
    }

    private static void AddTokens(IDictionary<string, double> vector, string? text, double weight)
    {
        foreach (var token in Tokenize(text))
            vector[token] = vector.TryGetValue(token, out var current) ? current + weight : weight;
    }

    private static IEnumerable<string> Tokenize(string? text)
    {
        var normalized = Normalize(text);
        return Regex.Matches(normalized, @"[a-z0-9]+")
            .Select(match => NormalizePlural(match.Value))
            .Where(token => token.Length > 1 && !StopWords.Contains(token));
    }

    private static string NormalizePlural(string token)
        => token.Length > 4 && token.EndsWith("s", StringComparison.Ordinal)
            ? token.Substring(0, token.Length - 1)
            : token;

    private static bool SameText(string first, string second)
        => !string.IsNullOrWhiteSpace(first)
            && string.Equals(Normalize(first), Normalize(second), StringComparison.Ordinal);

    private static string Normalize(string? text)
        => (text ?? string.Empty).RemoveAccent().ToLowerInvariant().Trim();

    private sealed class RankedBook(Book book, double score)
    {
        public Book Book { get; } = book;
        public double Score { get; } = score;
    }
}
