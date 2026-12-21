using System.Diagnostics;
using DawaiSehat.Prescription.Data;
using DawaiSehat.Prescription.Domain;

namespace DawaiSehat.Prescription.Features.Matching;

/// <summary>How long matching may take altogether (embedding and matcher call).</summary>
public sealed record MatchingBudget(TimeSpan Total)
{
    public static readonly MatchingBudget Default = new(TimeSpan.FromSeconds(30));
}

/// <summary>
/// Matches the items of a saved draft to the catalog: retrieve candidates, choose, apply the safety rules, save.
/// Only the match columns are written; the read text is never changed. It never throws: a failure leaves the items
/// unmatched and the upload still succeeds. It takes NO request token on purpose: it has its own time budget, and a
/// caller who disconnects does not leave the draft half matched.
/// </summary>
public sealed class ItemMatcher(
    PrescriptionDbContext db, CandidateRetriever retriever, IMedicineMatcher matcher, ScoreMatcher fallback,
    MatchingBudget budget, TimeProvider time, ILogger<ItemMatcher> logger)
{
    public async Task MatchAsync(PrescriptionDraft draft)
    {
        if (draft.Items.Count == 0) return;
        var items = draft.Items.OrderBy(i => i.Position).ToList();
        try
        {
            using var deadline = new CancellationTokenSource(budget.Total);
            var queries = items.Select(i => MatchQuery.From(i.ExtractedName, i.Strength)).ToList();
            var candidates = await retriever.RetrieveAsync(queries, CancellationToken.None, deadline.Token);
            var toMatch = items.Select((item, i) => new ItemToMatch(
                item.ExtractedName, item.Strength ?? StrengthText.FindInName(queries[i].Name, ""), candidates[i], queries[i].WrittenForm)).ToList();
            if (toMatch.All(i => i.Candidates.Count == 0)) return; // nothing to choose from: no model call

            var result = await ChooseAsync(draft.Id, toMatch, deadline.Token);
            for (var i = 0; i < items.Count; i++) await ApplyAsync(items[i], queries[i], candidates[i], result.Choices[i]);
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError("Matching failed for prescription {PrescriptionId}: {ErrorType}", draft.Id, ex.GetType().Name);
            foreach (var item in items) Clear(item); // the answer must show what is in the database: no matches
        }
    }

    // An AI matcher gets a row in extraction_runs; when it fails or takes too long, the spelling-only matcher takes over.
    private async Task<MatcherResult> ChooseAsync(Guid prescriptionId, List<ItemToMatch> items, CancellationToken deadline)
    {
        if (matcher.ModelName is not { } model) return await matcher.ChooseAsync(items, CancellationToken.None);

        var stopwatch = Stopwatch.StartNew();
        var run = new ExtractionRun { Id = Guid.NewGuid(), PrescriptionId = prescriptionId, Model = model, CreatedAt = time.GetUtcNow().UtcDateTime };
        MatcherResult result;
        try
        {
            // WaitAsync: the budget holds even for a matcher that ignores its token.
            result = await matcher.ChooseAsync(items, deadline).WaitAsync(deadline);
            if (result.Choices.Count != items.Count) throw new MedicineMatcherException("MatcherInvalidOutput", "Wrong number of choices.");
            run.InputTokens = result.InputTokens;
            run.OutputTokens = result.OutputTokens;
        }
        catch (Exception ex)
        {
            var error = ex as MedicineMatcherException;
            run.ErrorType = deadline.IsCancellationRequested ? "MatcherTimeout" : error?.ErrorType ?? "MatcherError";
            logger.LogError("Matcher call failed for prescription {PrescriptionId}: {ErrorType}, status {StatusCode}",
                prescriptionId, run.ErrorType, error?.StatusCode);
            result = await fallback.ChooseAsync(items, CancellationToken.None);
        }
        run.DurationMs = (int)stopwatch.ElapsedMilliseconds;
        db.ExtractionRuns.Add(run); // saved together with the matches
        return result;
    }

    private async Task ApplyAsync(PrescriptionItem item, MatchQuery query, List<MatchCandidate> candidates, MatchChoice choice)
    {
        // Checked again here, whatever the matcher is: only a candidate of THIS item can be stored.
        if (candidates.FirstOrDefault(c => c.Id == choice.CandidateId) is not { } chosen) return;

        var read = new ReadMedicine(query.Name, item.Strength, query.WrittenForm);
        List<string> strengths = MatchSafety.StrengthOf(read, chosen.BrandName) is null
            ? await retriever.StrengthsOfAsync(chosen, byGeneric: chosen.GenericScore >= chosen.BrandScore, CancellationToken.None)
            : [];
        var safe = MatchSafety.Apply(
            read, new ChosenMedicine(chosen.BrandName, chosen.Strength, chosen.Form, chosen.NameScore, strengths), choice.Confidence);

        item.MatchedMedicineId = chosen.Id;
        item.Confidence = safe.Confidence;
        item.StrengthMismatch = safe.StrengthMismatch;
        item.StrengthUnverified = safe.StrengthUnverified;
        item.FormMismatch = safe.FormMismatch;
    }

    private static void Clear(PrescriptionItem item)
    {
        item.MatchedMedicineId = null;
        item.Confidence = null;
        item.StrengthMismatch = false;
        item.StrengthUnverified = false;
        item.FormMismatch = false;
    }
}
