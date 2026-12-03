using System.Text.RegularExpressions;
namespace ProcessImage;

public static class ContactExtractor
{
    public static Contacts Extract(string text)
    {
        if (text.Length > ProcessingPolicy.MaxOcrChars) throw new InputRejected();
        if (string.IsNullOrWhiteSpace(text)) return new(null, null, null, "NO_OCR_TEXT");
        var name = ExtractFullNameFromOcr(text);
        var email = ExtractEmail(text);
        var phone = ExtractPhone(text);
        if (email?.Length > 254) email = null;
        if (phone?.Length > 64) phone = null;
        return new(name, email, phone,
            name != null && email != null && phone != null ? "CONTACT_DONE" : "CONTACT_PARTIAL");
    }
        private static string? ExtractEmail(string text)
        {
            Match match = Regex.Match(
                text,
                @"[A-Z0-9._%+\-]+@[A-Z0-9.\-]+\.[A-Z]{2,}",
                RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200)
            );

            if (match.Success)
            {
                return match.Value.Trim();
            }

            return null;
        }

        private static string? ExtractPhone(string text)
        {
            Match labeledPhone = Regex.Match(
                text,
                @"(?im)^\s*(tel\.?|telefon|phone|mobile|mobil)\s*[:\-]?\s*(\+?\d[\d\s().\-]{6,}\d)", RegexOptions.None, TimeSpan.FromMilliseconds(200)
            );

            if (labeledPhone.Success)
            {
                return NormalizePhone(labeledPhone.Groups[2].Value);
            }

            return null;
        }

        private static string? NormalizePhone(string rawPhone)
        {
            string trimmed = Regex.Replace(rawPhone.Trim(), @"\s+", " ", RegexOptions.None, TimeSpan.FromMilliseconds(200));
            string digitsOnly = Regex.Replace(trimmed, @"\D", "", RegexOptions.None, TimeSpan.FromMilliseconds(200));

            if (digitsOnly.Length < 9 || digitsOnly.Length > 15)
            {
                return null;
            }

            return trimmed;
        }

       private static string? ExtractFullNameFromOcr(string text)
{
    string[] lines = text
        .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

    foreach (string rawLine in lines.Take(20))
    {
        string line = CleanOcrLine(rawLine);

        if (string.IsNullOrWhiteSpace(line))
        {
            continue;
        }

        if (ShouldSkipFullNameLine(line))
        {
            continue;
        }

        if (IsLikelyFullName(line))
        {
            return line;
        }
    }

    return null;
}
private static string CleanOcrLine(string line)
{
    line = line.Trim();
    line = Regex.Replace(line, @"^[•\-–—\s]+", "", RegexOptions.None, TimeSpan.FromMilliseconds(200));
    line = Regex.Replace(line, @"\s+", " ", RegexOptions.None, TimeSpan.FromMilliseconds(200));

    return line.Trim();
}

private static bool ShouldSkipFullNameLine(string line)
{
    string lower = line.ToLowerInvariant();

    string[] skipWords =
    {
        "curriculum",
        "vitae",
        "resume",
        "životopis",
        "cv",
        "email",
        "e-mail",
        "phone",
        "telefon",
        "mobile",
        "mobil",
        "address",
        "adresa",
        "profile",
        "profil"
    };

    return skipWords.Any(lower.Contains);
}

private static bool IsLikelyFullName(string line)
{
    if (line.Length > 80)
    {
        return false;
    }

    string[] words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    if (words.Length < 2 || words.Length > 4)
    {
        return false;
    }

    return Regex.IsMatch(
        line,
        @"^\p{Lu}[\p{L}'\-]+(?:\s+\p{Lu}[\p{L}'\-]+){1,3}$", RegexOptions.None, TimeSpan.FromMilliseconds(200)
    );
}

}
