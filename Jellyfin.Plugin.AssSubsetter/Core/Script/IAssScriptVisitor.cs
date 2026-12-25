using System;

namespace Jellyfin.Plugin.AssSubsetter.Core.Script;

/// <summary>Receives what <see cref="AssScriptReader"/> finds in a script, in document order within each pass.</summary>
internal interface IAssScriptVisitor
{
    /// <summary>Gets a value indicating whether the visitor needs the characters libass looks up in each font.</summary>
    bool CollectsCharacters { get; }

    /// <summary>Decides whether a Dialogue line needs to be read; skipping it never changes how later lines read.</summary>
    /// <param name="line">The whole line, without leading spaces.</param>
    /// <returns>True to read the line.</returns>
    bool ShouldReadEvent(ReadOnlySpan<char> line);

    /// <summary>Receives the family name a Style line gives, without the vertical '@' prefix.</summary>
    /// <param name="start">The name's offset in the script.</param>
    /// <param name="length">The name's length, without trailing spaces.</param>
    /// <param name="valueEnd">The end of the field, including any trailing spaces a renamed value replaces.</param>
    void OnStyleFontName(int start, int length, int valueEnd);

    /// <summary>Receives the family name of a \fn tag that libass applies, without the vertical '@' prefix.</summary>
    /// <param name="start">The name's offset in the script.</param>
    /// <param name="length">The name's length.</param>
    void OnOverrideFontName(int start, int length);

    /// <summary>Selects the font that the following characters are looked up in.</summary>
    /// <param name="family">The family name, without the vertical '@' prefix.</param>
    /// <param name="weight">The weight libass requests.</param>
    /// <param name="italic">Whether libass requests italic.</param>
    /// <param name="named">Whether the script names the family; libass gives <see cref="AssScriptReader.UnnamedFamily"/> to text it names none for.</param>
    void OnFont(ReadOnlySpan<char> family, int weight, bool italic, bool named);

    /// <summary>Receives a character libass looks up in the selected font.</summary>
    /// <param name="codepoint">The Unicode scalar, or a lone UTF-16 surrogate.</param>
    void OnCharacter(uint codepoint);
}
