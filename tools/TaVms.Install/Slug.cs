using System.Text;
using System.Text.RegularExpressions;

namespace TaVms.Install;

/// <summary>
/// Slugs are the only human-chosen identifiers of an installation and of an instance:
/// 2..20 characters, a lower-case ASCII letter first, lower-case letters/digits/'-' in the
/// middle and a letter or digit last. A manual value is validated as written; an empty one is
/// derived from the short host name, which only ever seeds a new value and never replaces one.
/// </summary>
public static partial class Slug
{
  public const int MinLength = 2;
  public const int MaxLength = 20;

  [GeneratedRegex(@"^[a-z][a-z0-9-]{0,18}[a-z0-9]\z", RegexOptions.CultureInvariant)]
  private static partial Regex Pattern();

  public static bool IsValid(string? value) => value is not null && Pattern().IsMatch(value);

  public static string Require(string? value, string what)
  {
    if (value is null || value.Length == 0)
      throw new ManifestException($"{what} is empty");
    if (!IsValid(value))
      throw new ManifestException(
        $"{what} '{value}' is not a valid slug: 2-20 characters, a lower-case letter first, " +
        "then lower-case letters, digits or '-', ending with a letter or digit");
    return value;
  }

  /// <summary>
  /// A value derived from a host name when the manifest left the field empty. Only the short host
  /// name (the part before the first dot) is used; every character outside [a-z0-9] becomes part
  /// of one '-', edges are trimmed, 'pc-' is prefixed when the result does not start with a
  /// letter, and room for '-N' is kept before the first free number starting at 1.
  /// </summary>
  public static string FromHostName(string hostName, Func<string, bool> isTaken)
  {
    var shortName = hostName.Split('.', 2)[0];
    var builder = new StringBuilder(shortName.Length);
    var pendingDash = false;
    foreach (var raw in shortName)
    {
      var c = raw is >= 'A' and <= 'Z' ? (char)(raw + ('a' - 'A')) : raw;
      if ((c is >= 'a' and <= 'z') || (c is >= '0' and <= '9'))
      {
        if (pendingDash && builder.Length > 0) builder.Append('-');
        pendingDash = false;
        builder.Append(c);
      }
      else
      {
        pendingDash = true;
      }
    }
    var stem = builder.ToString().Trim('-');
    if (stem.Length == 0)
      stem = "pc";
    else if (stem[0] is < 'a' or > 'z')
      stem = "pc-" + stem;
    // Only a leading letter is mandatory; nothing after the first character is invalid now.
    stem = stem.TrimEnd('-');
    if (stem.Length == 0 || stem[0] is < 'a' or > 'z')
      stem = "pc";

    for (var number = 1; ; number++)
    {
      var suffix = $"-{number}";
      var room = MaxLength - suffix.Length;
      var prefix = stem.Length > room ? stem[..room].TrimEnd('-') : stem;
      if (prefix.Length == 0 || prefix[0] is < 'a' or > 'z')
        prefix = "pc";
      var candidate = prefix + suffix;
      if (IsValid(candidate) && !isTaken(candidate))
        return candidate;
    }
  }
}
