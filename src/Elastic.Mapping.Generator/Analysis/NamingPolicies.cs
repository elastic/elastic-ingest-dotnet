// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Globalization;
using System.Text;

namespace Elastic.Mapping.Generator.Analysis;

/// <summary>
/// The property naming policies of System.Text.Json, ported rule for rule so that the field name the
/// generator derives is the name the serializer writes (<c>HTTPStatus</c> is <c>httpStatus</c>, not <c>hTTPStatus</c>).
/// <c>NamingPolicyParityTests</c> compares them with <c>JsonNamingPolicy</c>.
/// </summary>
internal static class NamingPolicies
{
	/// <summary>The rules of <c>JsonNamingPolicy.CamelCase</c>: lower-case the leading run of capitals, except the last one when a lower-case letter follows it.</summary>
	public static string CamelCase(string name)
	{
		if (string.IsNullOrEmpty(name) || !char.IsUpper(name[0]))
			return name;

		var chars = name.ToCharArray();
		for (var i = 0; i < chars.Length; i++)
		{
			if (i == 1 && !char.IsUpper(chars[i]))
				break;

			var hasNext = i + 1 < chars.Length;

			// stop when the next character is already lower case: it starts a new word
			if (i > 0 && hasNext && !char.IsUpper(chars[i + 1]))
			{
				// a following space ends the word, so the current character still is lowered
				if (chars[i + 1] == ' ')
					chars[i] = char.ToLowerInvariant(chars[i]);

				break;
			}

			chars[i] = char.ToLowerInvariant(chars[i]);
		}

		return new string(chars);
	}

	/// <summary>The rules of <c>JsonNamingPolicy.SnakeCaseLower</c> and its upper, kebab-lower and kebab-upper siblings.</summary>
	public static string Separated(string name, char separator, bool upper)
	{
		if (string.IsNullOrEmpty(name))
			return name;

		var sb = new StringBuilder(name.Length + 4);
		var state = SeparatorState.NotStarted;

		for (var i = 0; i < name.Length; i++)
		{
			var current = name[i];
			switch (char.GetUnicodeCategory(current))
			{
				case UnicodeCategory.UppercaseLetter:
					switch (state)
					{
						case SeparatorState.LowercaseLetterOrDigit:
						case SeparatorState.SpaceSeparator:
							// a capital after lower case letters or spaces starts a new word
							_ = sb.Append(separator);
							break;
						case SeparatorState.UppercaseLetter:
							// inside a run of capitals, only its last one starts a word, when a lower case letter follows
							if (i + 1 < name.Length && char.IsLower(name[i + 1]))
								_ = sb.Append(separator);
							break;
					}

					current = upper ? char.ToUpperInvariant(current) : char.ToLowerInvariant(current);
					state = SeparatorState.UppercaseLetter;
					break;

				case UnicodeCategory.LowercaseLetter:
				case UnicodeCategory.DecimalDigitNumber:
					if (state == SeparatorState.SpaceSeparator)
						_ = sb.Append(separator);

					current = upper ? char.ToUpperInvariant(current) : char.ToLowerInvariant(current);
					state = SeparatorState.LowercaseLetterOrDigit;
					break;

				case UnicodeCategory.SpaceSeparator:
					// a space only becomes a separator when a letter follows it
					if (state != SeparatorState.NotStarted)
						state = SeparatorState.SpaceSeparator;
					continue;

				default:
					// anything else is copied and starts over
					_ = sb.Append(current);
					state = SeparatorState.NotStarted;
					continue;
			}

			_ = sb.Append(current);
		}

		return sb.ToString();
	}

	private enum SeparatorState
	{
		NotStarted,
		UppercaseLetter,
		LowercaseLetterOrDigit,
		SpaceSeparator
	}
}
