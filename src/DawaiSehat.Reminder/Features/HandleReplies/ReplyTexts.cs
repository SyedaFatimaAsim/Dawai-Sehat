namespace DawaiSehat.Reminder.Features.HandleReplies;

/// <summary>
/// Every fixed text we send back to a patient, in one place.
/// FOR FATIMA TO REVIEW (native speaker): spelling, tone and respect (aap) of every line below.
/// No AI writes these. They contain no medical advice. The unwell text does NOT promise that a caregiver is
/// told, because caregiver alerts are not built yet.
/// REVIEW NOTE (STOP / START): StopConfirmation tells the patient to write "START". The welcome template is approved by
/// Meta and cannot change, so this free-text answer carries the restart hint. StartConfirmation is new:
/// check wording and respect. The accepted words are in ReplyHandler (StopWords, StartWords).
/// </summary>
public static class ReplyTexts
{
    /// <summary>Answer to STOP. Reminders end; tells how to start again.</summary>
    public const string StopConfirmation =
        "Theek hai, ab aap ko dawai ki yaad dehani nahi bheji jayegi. Dobara shuru karne ke liye START likhein.";

    /// <summary>Answer to START from an opted-out patient.</summary>
    public const string StartConfirmation =
        "Shukriya, dawai ki yaad dehani dobara shuru kar di gayi hai. Band karne ke liye STOP likhein.";

    /// <summary>Answer to "le li".</summary>
    public const string Taken =
        "Shukriya, bohat achha. Allah aap ko sehat de.";

    /// <summary>Answer to "baad mein", "abhi nahi". The dose stays open.</summary>
    public const string Later =
        "Theek hai. Jab dawai le len to 'le li' likh dein.";

    /// <summary>Answer to "nahi", "bhool gaya". The dose stays open.</summary>
    public const string NotTaken =
        "Koi baat nahi, aisa ho jata hai. Jab dawai le len to 'le li' likh dein.";

    /// <summary>Safety message for an unwell patient: no advice, no promise of an alert, points to family, doctor and 1122.</summary>
    public const string Unwell =
        "Aap ki tabiyat theek nahi lag rahi. Meherbani karke abhi apne ghar walon ya doctor se rabta karein. "
        + "Agar halat ziyada kharab ho to foran 1122 par call karein.";

    /// <summary>When the reply is not understood: a plain yes/no question.</summary>
    public const string Unknown =
        "Maaf kijiye, samajh nahi aaya. Kya aap ne dawai le li? Meherbani karke 'Haan' ya 'Nahi' likh dein.";
}
