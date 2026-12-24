using System.Collections.ObjectModel;

namespace Jellyfin.Plugin.OpEdSync.Models;

/// <summary>
/// What an AnimeThemes lookup answered: the anime found and the errors reported in the body (GraphQL answers errors with
/// HTTP 200).
/// </summary>
/// <param name="Anime">Anime found.</param>
/// <param name="Errors">Error messages of the answer, empty when it went well.</param>
public sealed record GraphQlResult(Collection<Anime> Anime, Collection<string> Errors);
