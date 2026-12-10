using System;
using System.Text.RegularExpressions;
using FluentValidation;
using NzbDrone.Core.Annotations;
using NzbDrone.Core.Validation;

namespace NzbDrone.Core.Indexers.BandcampEmail
{
    /// <summary>How the IMAP connection is encrypted. There is deliberately no plain-text option.</summary>
    public enum BandcampImapSecurity
    {
        [FieldOption(Label = "SSL/TLS (usually port 993)")]
        SslOnConnect = 0,

        [FieldOption(Label = "STARTTLS (usually port 143)")]
        StartTls = 1
    }

    /// <summary>The Bandcamp download format requested for emailed releases.</summary>
    public enum BandcampEmailFormat
    {
        [FieldOption(Label = "FLAC")]
        Flac = 0,

        [FieldOption(Label = "MP3 V0")]
        Mp3V0 = 1,

        [FieldOption(Label = "MP3 320")]
        Mp3320 = 2,

        [FieldOption(Label = "ALAC")]
        Alac = 3,

        [FieldOption(Label = "WAV")]
        Wav = 4,

        [FieldOption(Label = "AIFF")]
        AiffLossless = 5,

        [FieldOption(Label = "Ogg Vorbis")]
        Vorbis = 6,

        [FieldOption(Label = "AAC")]
        AacHi = 7
    }

    public class BandcampEmailIndexerSettingsValidator : AbstractValidator<BandcampEmailIndexerSettings>
    {
        // A bare host name or address: no scheme, path, port or credentials.
        private static readonly Regex HostRegex = new(@"\A[A-Za-z0-9](?:[A-Za-z0-9.\-]*[A-Za-z0-9])?\z|\A\[[0-9A-Fa-f:.]+\]\z",
            RegexOptions.CultureInvariant);

        public BandcampEmailIndexerSettingsValidator()
        {
            RuleFor(c => c.Host).NotEmpty().WithMessage("IMAP server is required, for example imap.gmail.com");
            RuleFor(c => c.Host).Must(h => HostRegex.IsMatch(h?.Trim() ?? string.Empty))
                .When(c => !string.IsNullOrWhiteSpace(c.Host))
                .WithMessage("Enter only the server name, for example imap.gmail.com (no imap:// and no port)");
            RuleFor(c => c.Port).InclusiveBetween(1, 65535);
            RuleFor(c => c.Security).Must(v => Enum.IsDefined(typeof(BandcampImapSecurity), v)).WithMessage("Choose SSL/TLS or STARTTLS");
            RuleFor(c => c.Username).NotEmpty().WithMessage("IMAP username is required (usually your email address)");
            RuleFor(c => c.Password).NotEmpty().WithMessage("IMAP password is required (Gmail: an app password)");
            RuleFor(c => c.Folder).NotEmpty().WithMessage("Folder is required, for example INBOX");
            RuleFor(c => c.LookbackDays).InclusiveBetween(BandcampEmailIndexerSettings.MinLookbackDays, BandcampEmailIndexerSettings.MaxLookbackDays);
            RuleFor(c => c.Format).Must(v => Enum.IsDefined(typeof(BandcampEmailFormat), v)).WithMessage("Choose a Bandcamp format");
            RuleFor(c => c.PageReadsPerSync).InclusiveBetween(1, BandcampEmailIndexerSettings.MaxPageReadsPerSync);
        }
    }

    public class BandcampEmailIndexerSettings : IIndexerSettings
    {
        public const int MinLookbackDays = 1;
        public const int MaxLookbackDays = 365;
        public const int MaxPageReadsPerSync = 10;

        private static readonly BandcampEmailIndexerSettingsValidator Validator = new();

        public BandcampEmailIndexerSettings()
        {
            Host = "imap.gmail.com";
            Port = 993;
            Security = (int)BandcampImapSecurity.SslOnConnect;
            Username = string.Empty;
            Password = string.Empty;
            Folder = "INBOX";
            LookbackDays = 30;
            Format = (int)BandcampEmailFormat.Flac;
            PageReadsPerSync = 3;
            BaseUrl = "https://bandcamp.com";
        }

        [FieldDefinition(0, Label = "IMAP Server", Type = FieldType.Textbox, HelpText = "The mailbox that receives Bandcamp's \"Your download from …\" emails, for example imap.gmail.com.")]
        public string Host { get; set; }

        [FieldDefinition(1, Label = "Port", Type = FieldType.Number, HelpText = "993 for SSL/TLS, 143 for STARTTLS.")]
        public int Port { get; set; }

        [FieldDefinition(2, Label = "Encryption", Type = FieldType.Select, SelectOptions = typeof(BandcampImapSecurity), HelpText = "The connection is always encrypted and the server certificate is checked.")]
        public int Security { get; set; }

        [FieldDefinition(3, Label = "Username", Type = FieldType.Textbox, HelpText = "Usually your email address.", Privacy = PrivacyLevel.Password)]
        public string Username { get; set; }

        [FieldDefinition(4, Label = "Password", Type = FieldType.Password, HelpText = "Gmail and most big providers need an app password (Gmail: turn on 2-Step Verification, then create one under App passwords). The mailbox is only ever read: nothing is marked read, moved or deleted.", Privacy = PrivacyLevel.Password)]
        public string Password { get; set; }

        [FieldDefinition(5, Label = "Folder", Type = FieldType.Textbox, HelpText = "Where the emails land. Gmail users who archive or filter them can use [Gmail]/All Mail.")]
        public string Folder { get; set; }

        [FieldDefinition(6, Label = "Only Starred Emails", Type = FieldType.Checkbox, HelpText = "Off: every Bandcamp download email in the folder counts, so anyone who knows your address could make Bandcamp send you a release that Lidarr then grabs. On: only emails you starred (flagged) count. The plugin only reads the star; it never sets it.")]
        public bool OnlyFlagged { get; set; }

        [FieldDefinition(7, Label = "Look Back", Type = FieldType.Number, Unit = "days", HelpText = "Only emails from this many days back are read, so old claims don't flood RSS. Older emailed links may also have expired.")]
        public int LookbackDays { get; set; }

        [FieldDefinition(8, Label = "Format", Type = FieldType.Select, SelectOptions = typeof(BandcampEmailFormat), HelpText = "The format each emailed release is offered and downloaded in. The release title carries the matching quality, so pick one your quality profile accepts.")]
        public int Format { get; set; }

        [FieldDefinition(9, Label = "Page Reads Per Sync", Type = FieldType.Number, Advanced = true, HelpText = "Each new email costs one read of its Bandcamp download page (for the release's real artist and title, since label emails name the label). This caps reads per RSS sync (shared by syncs that overlap); the rest wait for the next sync. Results are remembered.")]
        public int PageReadsPerSync { get; set; }

        // Required by IIndexerSettings; not shown. Emailed links always point at bandcamp.com.
        public string BaseUrl { get; set; }

        public int? EarlyReleaseLimit { get; set; }

        internal BandcampImapSecurity SecurityMode => (BandcampImapSecurity)Security;

        internal BandcampEmailFormat FormatChoice => (BandcampEmailFormat)Format;

        /// <summary>Bandcamp's own key for the chosen format, as used in <c>#format=…</c> and the download page.</summary>
        internal string FormatKey => FormatKeyFor(FormatChoice);

        internal static string FormatKeyFor(BandcampEmailFormat format) => format switch
        {
            BandcampEmailFormat.Flac => "flac",
            BandcampEmailFormat.Mp3V0 => "mp3-v0",
            BandcampEmailFormat.Mp3320 => "mp3-320",
            BandcampEmailFormat.Alac => "alac",
            BandcampEmailFormat.Wav => "wav",
            BandcampEmailFormat.AiffLossless => "aiff-lossless",
            BandcampEmailFormat.Vorbis => "vorbis",
            BandcampEmailFormat.AacHi => "aac-hi",
            _ => throw new ArgumentOutOfRangeException(nameof(format))
        };

        public NzbDroneValidationResult Validate()
        {
            return new NzbDroneValidationResult(Validator.Validate(this));
        }
    }
}
