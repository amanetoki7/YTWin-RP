using Meziantou.Framework.Win32;
using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace YTWin_RichPresence {
    /// <summary>
    /// Pushes the YouTube / YouTube Music playback state to a webhook, so that a web page can show what is playing right now
    /// (written for folita's "api/music_push" endpoint).
    ///
    /// One HTTP POST per notification, authenticated with a bearer token:
    ///
    ///   POST {WebhookUrl}
    ///   Authorization: Bearer {token}
    ///   Content-Type: application/json
    ///
    ///   { "event":  "playing" | "paused" | "stopped",
    ///     "source": "youtube_music" | "youtube"     (the site that is playing),
    ///     "track":  { "id": video ID, "key": stays the same for as long as the same item plays, "title", "artist", "album",
    ///                 "artists": [primary artist], "durationMs", "image", "artistUrl" },   (not sent with "stopped")
    ///     "positionMs": playback position when the browser was read (omitted if unknown),
    ///     "ageMs":      time since the browser was read,
    ///     "client":     "YTWin-RP/x.y.z" }
    ///
    /// What is sent: the same items that are scrobbled, i.e. what was detected as music, and other videos only if
    /// "Also scrobble videos that are not music" is enabled. Anything else counts as "nothing is playing".
    ///
    /// When notifications are sent:
    ///   - right away when the item, the play/pause state or its metadata (title, duration, cover, links) changes, and after a seek
    ///   - while playing: once per refresh period (Constants.RefreshPeriod), which doubles as a heartbeat
    ///   - while paused: every PausedHeartbeat
    ///   - "stopped": once, when there has been nothing to send for a few seconds, and when the app exits
    /// The receiver treats the playback as over when the notifications stop coming, so nothing is queued or replayed:
    /// a failed notification is simply followed by a newer one (with a back-off while the endpoint keeps failing).
    /// </summary>
    internal sealed class FolitaWebhookClient {
        // refreshes also happen between the timer ticks (media session events): without a change, at most one notification per refresh period
        private static readonly TimeSpan PlayingHeartbeat = TimeSpan.FromSeconds(Constants.RefreshPeriod - 1);
        private static readonly TimeSpan PausedHeartbeat = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan MaxInfoAge = TimeSpan.FromSeconds(3 * Constants.RefreshPeriod);   // older than this = the tracker is failing; say nothing
        private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan RejectedBackoff = TimeSpan.FromMinutes(5);                       // the token was rejected
        private static readonly TimeSpan StoppedAfter = TimeSpan.FromSeconds(3);                          // nothing to send for this long (and for
        private const int StoppedAfterRefreshes = 2;                                                      // this many refreshes in a row) = it is over
        private const double SeekToleranceMs = 2500;   // the position may be this far from where the last notification put it before it counts as a seek

        // redirects are not followed: the bearer token is only ever sent to the configured URL
        private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(10) }) {
            Timeout = Timeout.InfiniteTimeSpan   // each request has its own timeout
        };

        /// <summary>What is sent in one notification (a copy: YouTubeMediaInfo keeps changing while a request is in flight).</summary>
        private sealed class Snapshot {
            public string Event = "stopped";
            public string Signature = "stopped";   // a different signature = something changed = notify right away
            public string Source = "";
            public string Key = "";
            public string? Id;
            public string Title = "";
            public string Artist = "";
            public string Album = "";
            public string PrimaryArtist = "";
            public long? DurationMs;
            public string? Image;
            public string? ArtistUrl;
            public long? PositionMs;
            public DateTime ReadAt = DateTime.UtcNow;
        }

        public readonly record struct Result(bool Ok, string Detail);

        private readonly Logger? logger;
        private readonly object gate = new();
        private string token = "";

        private Snapshot latest = new();          // the state at the last refresh (also used by the connection test)
        private Snapshot? pending;                // waiting to be sent (only the newest is kept)
        private bool sending;
        private int refreshesWithoutSong;
        private DateTime? nothingSince;
        private string? deliveredEvent;           // last notification the endpoint accepted (null = none yet)
        private string deliveredSignature = "";
        private long? deliveredPositionMs;
        private DateTime deliveredReadAt = DateTime.MinValue;
        private DateTime deliveredAt = DateTime.MinValue;
        private DateTime nextAttemptAt = DateTime.MinValue;
        private int failures;

        public FolitaWebhookClient(Logger? logger = null) {
            this.logger = logger;
            ReloadCredentials();
        }

        private static bool Enabled => Properties.Settings.Default.WebhookEnable;

        public static string ClientName => $"YTWin-RP/{Constants.ProgramVersion.TrimStart('v')}";

        /// <summary>Reads the token from the Windows Credential Manager (call again after it was changed).</summary>
        public void ReloadCredentials() {
            var value = ReadToken();
            lock (gate) {
                token = value;
                nextAttemptAt = DateTime.MinValue;   // try the new token on the next refresh
            }
        }

        public static string ReadToken() {
            try {
                return CredentialManager.ReadCredential(applicationName: Constants.WebhookCredentialTargetName)?.Password?.Trim() ?? "";
            } catch {
                return "";
            }
        }

        public static void WriteToken(string value) {
            value = value.Trim();
            if (value == "") {
                try {
                    CredentialManager.DeleteCredential(applicationName: Constants.WebhookCredentialTargetName);
                } catch {
                    // there was nothing to delete
                }
                return;
            }
            CredentialManager.WriteCredential(
                applicationName: Constants.WebhookCredentialTargetName,
                userName: "",
                secret: value,
                persistence: CredentialPersistence.LocalMachine);
        }

        /// <summary>The configured endpoint, or null if it may not be used (https only; plain http is accepted for this computer alone).</summary>
        private static Uri? Endpoint() {
            var url = Properties.Settings.Default.WebhookUrl?.Trim() ?? "";
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) {
                return null;
            }
            return uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback) ? uri : null;
        }

        /// <summary>Title and artist as they are shown: YouTube Music's data for songs, a cleaned-up video title otherwise (the rules of scrobbling, but with every artist).</summary>
        internal static (string Title, string Artist) DisplayFields(YouTubeMediaInfo info, bool cleanTitles) {
            if (info.IsMusic && !string.IsNullOrWhiteSpace(info.SongTitle)) {
                return (info.SongTitle!, info.SongArtist ?? info.ChannelName ?? info.Artist);
            }
            if (cleanTitles) {
                var (parsedArtist, parsedTitle) = TitleCleaner.SplitArtistTitle(TitleCleaner.Clean(info.Title));
                return (parsedTitle, parsedArtist ?? info.ChannelName ?? info.Artist);
            }
            return (info.Title, info.ChannelName ?? info.Artist);
        }

        private enum Verdict { Nothing, Wait, Send }

        /// <summary>Whether this item is reported: confirmed YouTube content that would be scrobbled (music, or any video if that is enabled).</summary>
        private static Verdict Judge(YouTubeMediaInfo? info, bool sendVideos) {
            if (info == null) {
                return Verdict.Nothing;
            }
            if (!info.IsResolved && info.Kind == MediaKind.Unknown && !info.ResolveGaveUp) {
                return Verdict.Wait;   // the lookup is still running: it is not known yet whether this is music
            }
            if (!info.IsConfirmedYouTube || (!info.IsMusic && !sendVideos)) {
                return Verdict.Nothing;
            }
            return Verdict.Send;
        }

        /// <summary>Called on every refresh of the tracker with the current item (null = nothing from YouTube is playing).</summary>
        public void Update(YouTubeMediaInfo? info) {
            var now = DateTime.UtcNow;
            var settings = Properties.Settings.Default;
            lock (gate) {
                if (info != null && now - info.PositionReadUtc > MaxInfoAge) {
                    return;   // the tracker could not read the browser lately: this is old data, not the current state
                }
                var verdict = Judge(info, settings.ScrobbleVideos);
                if (verdict == Verdict.Wait) {
                    return;
                }
                var snapshot = verdict == Verdict.Send ? Capture(info!, settings.CleanTitles) : new Snapshot();
                if (snapshot.Event == "stopped") {
                    refreshesWithoutSong++;
                    nothingSince ??= now;
                } else {
                    refreshesWithoutSong = 0;
                    nothingSince = null;
                }
                latest = snapshot;

                var usable = token != "" && Endpoint() != null;
                if (!settings.WebhookEnable || !usable) {
                    // switched off while a song was shown: say once that it is over, so that it does not linger on the page
                    var sayStopped = usable && deliveredEvent is "playing" or "paused";
                    deliveredEvent = null;   // start over when it is enabled again
                    pending = sayStopped ? new Snapshot() : null;
                    if (!sayStopped || sending) {
                        return;
                    }
                    sending = true;
                } else {
                    if (now < nextAttemptAt || !ShouldSend(snapshot, now)) {
                        return;
                    }
                    pending = snapshot;
                    if (sending) {
                        return;   // the running sender picks it up
                    }
                    sending = true;
                }
            }
            _ = Task.Run(SendPendingAsync);
        }

        private bool ShouldSend(Snapshot snapshot, DateTime now) {
            switch (snapshot.Event) {
                case "playing":
                    if (deliveredEvent != "playing" || deliveredSignature != snapshot.Signature || now - deliveredAt >= PlayingHeartbeat) {
                        return true;
                    }
                    // a seek: the position is not where the last notification said it would be by now
                    if (snapshot.PositionMs == null || deliveredPositionMs == null) {
                        return false;
                    }
                    var expected = deliveredPositionMs.Value + (snapshot.ReadAt - deliveredReadAt).TotalMilliseconds;
                    return Math.Abs(snapshot.PositionMs.Value - expected) > SeekToleranceMs;
                case "paused":
                    return deliveredEvent != "paused" || deliveredSignature != snapshot.Signature || now - deliveredAt >= PausedHeartbeat;
                default:
                    return deliveredEvent != null && deliveredEvent != "stopped"
                        && refreshesWithoutSong >= StoppedAfterRefreshes && nothingSince != null && now - nothingSince.Value >= StoppedAfter;
            }
        }

        private static Snapshot Capture(YouTubeMediaInfo info, bool cleanTitles) {
            var (title, artist) = DisplayFields(info, cleanTitles);
            if (string.IsNullOrWhiteSpace(title)) {
                return new Snapshot();
            }
            var snapshot = new Snapshot {
                Event = info.IsPaused ? "paused" : "playing",
                Source = info.Site == YouTubeSite.YouTubeMusic ? "youtube_music" : "youtube",
                // what the browser reports does not change while the item plays, unlike the looked-up title: the receiver
                // uses it to tell that a notification with better metadata still belongs to the same playback
                Key = $"{info.Title}|{info.Artist}",
                Id = info.VideoId,
                Title = title,
                Artist = artist ?? "",
                Album = (info.IsMusic ? info.SongAlbum ?? info.Album : null) ?? "",
                DurationMs = info.DurationSeconds is > 0 ? info.DurationSeconds.Value * 1000L : null,
                Image = info.ThumbnailUrl,
                ArtistUrl = info.ChannelUrl,
                PositionMs = info.CurrentTime is >= 0 ? (long)Math.Round(info.CurrentTime.Value * 1000) : null,
                ReadAt = info.PositionReadUtc,
            };
            snapshot.PrimaryArtist = TextMatch.PrimaryArtist(snapshot.Artist);
            // while paused, the position is part of the signature (seeking while paused is a change worth sending)
            snapshot.Signature = string.Join('\u001f',
                snapshot.Event, snapshot.Source, snapshot.Key, snapshot.Id, snapshot.Title, snapshot.Artist, snapshot.Album,
                snapshot.DurationMs, snapshot.Image, snapshot.ArtistUrl,
                info.IsPaused ? (snapshot.PositionMs / 1000)?.ToString() ?? "" : "");
            return snapshot;
        }

        private async Task SendPendingAsync() {
            while (true) {
                Snapshot snapshot;
                lock (gate) {
                    if (pending == null) {
                        sending = false;
                        return;
                    }
                    (snapshot, pending) = (pending, null);
                }
                await SendAsync(snapshot);
            }
        }

        /// <summary>Sends one notification and records the outcome (what was delivered, or when to try again).</summary>
        private async Task<Result> SendAsync(Snapshot snapshot) {
            Uri? endpoint;
            string bearer;
            lock (gate) {
                endpoint = Endpoint();
                bearer = token;
            }
            if (endpoint == null) {
                return new Result(false, "The URL must start with https://");
            }
            if (bearer == "") {
                return new Result(false, "No token");
            }

            var status = 0;
            TimeSpan? retryAfter = null;
            string detail;
            try {
                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                request.Headers.TryAddWithoutValidation("User-Agent", ClientName);
                request.Content = new ByteArrayContent(Serialize(snapshot));
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
                using var timeout = new CancellationTokenSource(RequestTimeout);
                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                status = (int)response.StatusCode;
                retryAfter = response.Headers.RetryAfter?.Delta;
                detail = $"HTTP {status}";
            } catch (OperationCanceledException) {
                detail = "Timed out";
            } catch (Exception ex) {
                detail = ex.InnerException?.Message ?? ex.Message;
            }

            var ok = status >= 200 && status < 300;
            var now = DateTime.UtcNow;
            lock (gate) {
                if (ok) {
                    if (failures > 0) {
                        logger?.Log("[Webhook] Notifications are being delivered again");
                    }
                    (deliveredEvent, deliveredSignature, deliveredAt) = (snapshot.Event, snapshot.Signature, now);
                    (deliveredPositionMs, deliveredReadAt) = (snapshot.PositionMs, snapshot.ReadAt);
                    (failures, nextAttemptAt) = (0, DateTime.MinValue);
                } else {
                    failures++;
                    TimeSpan wait;
                    if (status == (int)HttpStatusCode.Unauthorized || status == (int)HttpStatusCode.Forbidden) {
                        wait = RejectedBackoff;
                    } else if (retryAfter is { } delta && delta > TimeSpan.Zero) {
                        wait = delta < RejectedBackoff ? delta : RejectedBackoff;
                    } else {
                        // 5 s, 10 s, 20 s, 40 s, 60 s, ... (the first retry is the next refresh)
                        wait = TimeSpan.FromSeconds(Math.Min(MaxBackoff.TotalSeconds, Constants.RefreshPeriod * Math.Pow(2, Math.Min(failures - 1, 6))));
                        wait -= TimeSpan.FromSeconds(1);   // the refresh timer is not exact: do not miss the refresh that falls on the boundary
                    }
                    nextAttemptAt = now + wait;
                    logger?.Log($"[Webhook] Could not deliver \"{snapshot.Event}\": {detail}");
                }
            }
            return new Result(ok, detail);
        }

        private static byte[] Serialize(Snapshot snapshot) {
            using var stream = new MemoryStream();
            using (var json = new Utf8JsonWriter(stream)) {
                json.WriteStartObject();
                json.WriteString("event", snapshot.Event);
                if (snapshot.Event != "stopped") {
                    json.WriteString("source", snapshot.Source);
                    json.WriteStartObject("track");
                    if (!string.IsNullOrEmpty(snapshot.Id)) {
                        json.WriteString("id", snapshot.Id);
                    }
                    json.WriteString("key", snapshot.Key);
                    json.WriteString("title", snapshot.Title);
                    json.WriteString("artist", snapshot.Artist);
                    json.WriteString("album", snapshot.Album);
                    if (snapshot.PrimaryArtist != "") {
                        json.WriteStartArray("artists");
                        json.WriteStringValue(snapshot.PrimaryArtist);
                        json.WriteEndArray();
                    }
                    if (snapshot.DurationMs != null) {
                        json.WriteNumber("durationMs", snapshot.DurationMs.Value);
                    }
                    if (!string.IsNullOrEmpty(snapshot.Image)) {
                        json.WriteString("image", snapshot.Image);
                    }
                    if (!string.IsNullOrEmpty(snapshot.ArtistUrl)) {
                        json.WriteString("artistUrl", snapshot.ArtistUrl);
                    }
                    json.WriteEndObject();
                    if (snapshot.PositionMs != null) {
                        json.WriteNumber("positionMs", snapshot.PositionMs.Value);
                    }
                    json.WriteNumber("ageMs", Math.Max(0, (long)(DateTime.UtcNow - snapshot.ReadAt).TotalMilliseconds));
                }
                json.WriteString("client", ClientName);
                json.WriteEndObject();
            }
            return stream.ToArray();
        }

        /// <summary>Sends the current state right now, ignoring the back-off (the "Save and test" button of the settings window).</summary>
        public async Task<Result> TestAsync() {
            Snapshot snapshot;
            lock (gate) {
                snapshot = latest;
                nextAttemptAt = DateTime.MinValue;
            }
            return await SendAsync(snapshot);
        }

        /// <summary>Says that the playback is over (the app is exiting). Waits for the request, but not for long.</summary>
        public void Stop() {
            lock (gate) {
                if (!Enabled || deliveredEvent == null || deliveredEvent == "stopped") {
                    return;
                }
                pending = null;
            }
            try {
                Task.Run(() => SendAsync(new Snapshot())).Wait(TimeSpan.FromSeconds(3));
            } catch {
                // exiting anyway: the receiver notices that the notifications stopped
            }
        }
    }
}
