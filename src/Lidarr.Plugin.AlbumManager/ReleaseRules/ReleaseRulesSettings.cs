using FluentValidation;
using NzbDrone.Core.Annotations;
using NzbDrone.Core.ThingiProvider;
using NzbDrone.Core.Validation;

namespace Lidarr.Plugin.AlbumManager.Rules
{
    public enum TrackCountPreference
    {
        [FieldOption(Label = "Most tracks (Lidarr default)")]
        MostTracks = 0,

        [FieldOption(Label = "Fewest tracks")]
        FewestTracks = 1,

        [FieldOption(Label = "Most common track count")]
        MostCommon = 2
    }

    // Values kept from the earlier three-option version: 1 ("only releases I chose") and 2 ("always")
    // both mean On now; see ReleaseRulesService.RequiredDownloadRelease.
    public enum DownloadTrackCountMode
    {
        [FieldOption(Label = "Off")]
        Off = 0,

        [FieldOption(Label = "On")]
        On = 1
    }

    public class ReleaseRulesSettingsValidator : AbstractValidator<ReleaseRulesSettings>
    {
        public ReleaseRulesSettingsValidator()
        {
            RuleForEach(c => c.Preferred)
                .Must(kv => !string.IsNullOrWhiteSpace(kv.Key) && int.TryParse(kv.Value, out _))
                .WithMessage("Each preferred term needs a whole-number score (e.g. Deluxe = -10)");
        }
    }

    public class ReleaseRulesSettings : IProviderConfig
    {
        private static readonly ReleaseRulesSettingsValidator Validator = new ReleaseRulesSettingsValidator();

        public ReleaseRulesSettings()
        {
            Required = Array.Empty<string>();
            Ignored = Array.Empty<string>();
            Preferred = Array.Empty<KeyValuePair<string, string>>();
            TrackCount = (int)TrackCountPreference.MostTracks;
            DownloadTrackCount = (int)DownloadTrackCountMode.On;
        }

        [FieldDefinition(0, Label = "Must Contain", Type = FieldType.Tag,
            HelpText = "The release must match at least one term. Terms match format (CD, Digital Media, Vinyl…), country, label, status, title and disambiguation; /regex/i for a regular expression.")]
        public IEnumerable<string> Required { get; set; }

        [FieldDefinition(1, Label = "Must Not Contain", Type = FieldType.Tag,
            HelpText = "Releases matching any of these terms are not picked.")]
        public IEnumerable<string> Ignored { get; set; }

        [FieldDefinition(2, Label = "Preferred", Type = FieldType.KeyValueList,
            HelpText = "Term and score; the highest total score wins. Use a negative score to avoid a term.")]
        public IEnumerable<KeyValuePair<string, string>> Preferred { get; set; }

        [FieldDefinition(3, Label = "Track Count", Type = FieldType.Select, SelectOptions = typeof(TrackCountPreference),
            HelpText = "Most common: the track count most of the album's releases share (usually the standard edition).")]
        public int TrackCount { get; set; }

        [FieldDefinition(4, Label = "Score", Type = FieldType.Number,
            HelpText = "Added to releases with this track count. 0 = only breaks ties.")]
        public int TrackCountScore { get; set; }

        [FieldDefinition(5, Label = "Prefer Latin Script", Type = FieldType.Checkbox,
            HelpText = "Prefer releases whose title uses only Latin letters ('Hoshi' over '星').")]
        public bool PreferLatin { get; set; }

        [FieldDefinition(6, Label = "Score", Type = FieldType.Number,
            HelpText = "Added to Latin-script releases. 0 = only breaks ties.")]
        public int LatinScore { get; set; }

        [FieldDefinition(7, Label = "Download Track Count", Type = FieldType.Select, SelectOptions = typeof(DownloadTrackCountMode),
            HelpText = "Reject search results whose number of audio files differs from the album's selected release, so the right edition is downloaded. Needs an indexer that lists the files (slskd via Tubifarry).")]
        public int DownloadTrackCount { get; set; }

        public NzbDroneValidationResult Validate()
        {
            return new NzbDroneValidationResult(Validator.Validate(this));
        }
    }
}
