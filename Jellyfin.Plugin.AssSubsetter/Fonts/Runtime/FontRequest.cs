using System.Collections.Generic;
using Jellyfin.Plugin.AssSubsetter.Models;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Runtime;

/// <summary>One ASS font request of a subtitle: a family and style, and the characters drawn with it.</summary>
/// <param name="Descriptor">The requested family and style.</param>
/// <param name="Characters">The characters drawn with it.</param>
internal sealed record FontRequest(FontDescriptor Descriptor, IReadOnlyCollection<uint> Characters);
