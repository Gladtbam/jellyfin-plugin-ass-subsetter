using System.Collections.Generic;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>One Face of a selection and the subtitle characters it is embedded for.</summary>
/// <param name="Face">The selected Face.</param>
/// <param name="Characters">The characters in ascending order.</param>
public sealed record FontSelectionPart(RuntimeFontFace Face, IReadOnlyList<uint> Characters);
