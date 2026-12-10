namespace DawaiSehat.Reminder.Features.HandleReplies;

/// <summary>
/// Every fixed text we send back to a patient, in one place.
/// FOR FATIMA TO REVIEW (native speaker): spelling, tone and respect (aap) of every line below.
/// No AI writes these. They contain no medical advice. The unwell text does NOT promise that a caregiver is
/// told, because caregiver alerts are not built yet.
/// REVIEW NOTE: StopConfirmation says "ask your family" to start again, but there is NO restart path yet (nothing
/// clears opted_out_at). Decide the wording and the restart flow before real patients use this.
/// </summary>
public static class ReplyTexts
{
    /// <summary>Answer to STOP. Reminders end; nothing is promised about how to start again.</summary>
    public const string StopConfirmation =
        "Theek hai, ab aap ko dawai ki yaad dehani nahi bheji jayegi. Dobara chahiye to apne ghar walon se kahein.";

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
