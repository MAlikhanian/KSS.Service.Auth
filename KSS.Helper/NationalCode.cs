namespace KSS.Helper
{
    /// <summary>
    /// The national-code canonicaliser, rule for rule the same as Person's NationalCode.Canonicalize, so that a
    /// linked account's User.Username equals Person.NationalId. Person's unit tests are the reference vectors.
    /// </summary>
    public static class NationalCode
    {
        /// <summary>
        /// Folds Persian and Arabic-Indic digits to ASCII, drops every non-digit, left-pads 8 or 9 digits to 10,
        /// then requires exactly 10 digits, not all the same, with a valid check digit. Null when invalid.
        /// </summary>
        public static string? Canonicalize(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;

            var digits = new System.Text.StringBuilder(raw.Length);
            foreach (var c in raw)
            {
                if (c is >= '0' and <= '9') digits.Append(c);
                else if (c is >= '۰' and <= '۹') digits.Append((char)('0' + (c - '۰')));   // Persian
                else if (c is >= '٠' and <= '٩') digits.Append((char)('0' + (c - '٠')));   // Arabic-Indic
            }

            var code = digits.ToString();
            if (code.Length is 8 or 9) code = code.PadLeft(10, '0');
            if (code.Length != 10) return null;
            if (code.All(d => d == code[0])) return null;

            var sum = 0;
            for (var i = 0; i < 9; i++) sum += (code[i] - '0') * (10 - i);
            var r = sum % 11;
            var check = code[9] - '0';
            return (r < 2 ? check == r : check == 11 - r) ? code : null;
        }

        /// <summary>The only form a national code may take in a log line: first 3 digits, five dots, last 2.</summary>
        public static string Mask(string? code)
            => code is { Length: 10 } ? code[..3] + "•••••" + code[^2..] : "•••";
    }
}
