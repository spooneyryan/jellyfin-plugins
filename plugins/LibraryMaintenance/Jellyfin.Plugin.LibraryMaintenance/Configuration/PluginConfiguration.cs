using System;
using System.Diagnostics.CodeAnalysis;
using Jellyfin.Plugin.LibraryMaintenance.Duplicates.Normalization;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.LibraryMaintenance.Configuration;

/// <summary>
/// The plugin's settings, in Jellyfin's XML file <c>plugins/configurations/Jellyfin.Plugin.LibraryMaintenance.xml</c>:
/// Duplicates' fields, Move's, and the two the kit reads for the web client's script.
/// </summary>
/// <remarks>
/// <para>Settings whose values are names (<see cref="DefaultMatchMode"/> and the like) are strings, so a value a newer
/// build wrote never stops the file from loading; each reader takes its default for anything it doesn't know. An element
/// this class doesn't have (one a development build wrote) is ignored when the file is read and dropped at the next
/// save.</para>
/// <para>The Settings tab shows the fields in <c>SettingsRules.Fields</c>. <see cref="ShowDetailPageButton"/>,
/// <see cref="ShowInTvLayout"/>, <see cref="AllowedItemKinds"/>, <see cref="AllowCrossLibraryMoves"/>,
/// <see cref="MetadataCarryOver"/> and <see cref="LooseFileFolderMode"/> are on no page: they are changed in the file
/// only, and a save of the tab keeps them as they are.</para>
/// </remarks>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets a value indicating whether the Duplicates tab is shown and its API answers; off, the API
    /// answers 404.
    /// </summary>
    public bool DuplicatesEnabled { get; set; } = true;

    /// <summary>
    /// Gets or sets the match mode a viewer with no saved preference starts in: <c>TitleAndYear</c> or <c>Title</c>.
    /// </summary>
    public string DefaultMatchMode { get; set; } = "TitleAndYear";

    /// <summary>
    /// Gets or sets how a movie with no year groups in Title + Year mode: <c>MatchUnknownOnly</c> (only with other movies
    /// with no year) or <c>MatchAny</c>.
    /// </summary>
    public string UnknownYearPolicy { get; set; } = "MatchUnknownOnly";

    /// <summary>
    /// Gets or sets the libraries the index reads; empty means every <c>movies</c> and mixed library.
    /// <c>musicvideos</c> and the other types are never read.
    /// </summary>
    [SuppressMessage("Performance", "CA1819:Properties should not return arrays", Justification = "Jellyfin's XML serializer writes the settings file; an array round-trips there.")]
    public Guid[] IncludedLibraryIds { get; set; } = [];

    /// <summary>
    /// Gets or sets absolute folders whose movies the index leaves out, compared separator-aware and
    /// case-insensitive; for example a Bookmarks clip folder inside a Movies library.
    /// </summary>
    [SuppressMessage("Performance", "CA1819:Properties should not return arrays", Justification = "Jellyfin's XML serializer writes the settings file; an array round-trips there.")]
    public string[] ExcludedPathPrefixes { get; set; } = [];

    /// <summary>
    /// Gets or sets a value indicating whether a title's edition suffix (<see cref="EditionPhrases"/>) is cut before
    /// titles are compared (rule N4).
    /// </summary>
    public bool StripEditionSuffixes { get; set; } = true;

    /// <summary>
    /// Gets or sets the edition phrases rule N4 cuts, matched as a whole segment, case-insensitive.
    /// </summary>
    [SuppressMessage("Performance", "CA1819:Properties should not return arrays", Justification = "Jellyfin's XML serializer writes the settings file; an array round-trips there.")]
    public string[] EditionPhrases { get; set; } = [.. NormalizationOptions.DefaultEditionPhrases];

    /// <summary>
    /// Gets or sets the languages whose leading articles are dropped before titles are compared (rules N7 and N7b):
    /// <c>En</c> by default, any of <see cref="NormalizationOptions.ArticlesByLanguage"/>. The setting's text warns that
    /// N7b drops a first word that is an article even when it belongs to the title ("La La Land" becomes "La Land" with
    /// <c>Fr</c> or <c>Es</c>).
    /// </summary>
    [SuppressMessage("Performance", "CA1819:Properties should not return arrays", Justification = "Jellyfin's XML serializer writes the settings file; an array round-trips there.")]
    public string[] ArticleLanguages { get; set; } = ["En"];

    /// <summary>
    /// Gets or sets a value indicating whether the index is rebuilt after every library scan, even when nobody opened the
    /// page.
    /// </summary>
    public bool WarmIndexAfterScan { get; set; } = true;

    /// <summary>
    /// Gets or sets how long a request waits for an index build before it is answered from the old index:
    /// 0 to 30 seconds.
    /// </summary>
    public int RequestWaitSeconds { get; set; } = 5;

    /// <summary>
    /// Gets or sets a value indicating whether Move media is on; off, its entries are hidden and every
    /// <c>/LibraryMaintenance/Move</c> route answers 403 with the kit's <c>feature-disabled</c> problem type.
    /// </summary>
    public bool MoveEnabled { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the item "⋮" menu has the "Move media to new location" entry.
    /// </summary>
    public bool ShowInItemMenu { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the details page has a Move button (off by default). It reaches
    /// <c>Capabilities.ShowMoveDetailPageButton</c>; the web client has no such button, so it changes nothing on screen.
    /// </summary>
    public bool ShowDetailPageButton { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the Move entry shows in the TV layout (off by default). It reaches
    /// <c>Capabilities.ShowMoveInTvLayout</c>; the web client never shows the entry on the TV layout, so it changes
    /// nothing on screen.
    /// </summary>
    public bool ShowInTvLayout { get; set; }

    /// <summary>
    /// Gets or sets the item kinds that can be moved: <c>Movie</c>, <c>Episode</c>, <c>MusicVideo</c>. Other names are
    /// ignored.
    /// </summary>
    [SuppressMessage("Performance", "CA1819:Properties should not return arrays", Justification = "Jellyfin's XML serializer writes the settings file; an array round-trips there.")]
    public string[] AllowedItemKinds { get; set; } = ["Movie", "Episode", "MusicVideo"];

    /// <summary>
    /// Gets or sets a value indicating whether an item can move to another library of the same type; off, only
    /// to another folder of its own library.
    /// </summary>
    public bool AllowCrossLibraryMoves { get; set; } = true;

    /// <summary>
    /// Gets or sets which metadata a move would carry to the new item: <c>AllEditableFields</c>, <c>LockedFieldsOnly</c>
    /// or <c>None</c>. The preview's "Kept" list shows it.
    /// </summary>
    public string MetadataCarryOver { get; set; } = "AllEditableFields";

    /// <summary>
    /// Gets or sets the default of "Put it in its own folder" for a loose movie or music video file:
    /// <c>MatchDestination</c> (only when the chosen folder holds own-folder movies and no loose videos), <c>Never</c> or
    /// <c>Always</c>.
    /// </summary>
    public string LooseFileFolderMode { get; set; } = "MatchDestination";

    // The kit's two fields for the web client's script, which carries Move's item-menu entry and its dialog. Both are on
    // the Settings tab, in the export and in the import. On Jellyfin 10.11, Disable on Jellyfin's Plugins page is no way to
    // turn them off: its plugin discovery then deletes the plugin's folder at the next start (fixed in Jellyfin 12).

    /// <summary>
    /// Gets or sets a value indicating whether the plugin's script is added to the web client's <c>index.html</c>:
    /// Move's entry in the item "⋮" menu and its dialog. When off, the REST API and the Dashboard page still work. Read
    /// on every page load, so it applies without a restart. On a server that isn't Windows the script is never added.
    /// </summary>
    public bool EnableWebUi { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the server records the reports browsers send when a jellyfin-web element the
    /// script relies on is missing: one warning in the server log per element and web version, and
    /// the list in the Diagnostics tab. Browsers warn in their console either way.
    /// </summary>
    public bool ReportWebAnchorProblems { get; set; } = true;
}
