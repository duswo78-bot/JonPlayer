using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Xabe.FFmpeg.Downloader;
using YoutubeExplode;
using YoutubeExplode.Converter;
using YoutubeExplode.Videos;
using YoutubeExplode.Videos.Streams;

namespace JonPlayer
{
    public class YouTubeStreamInfo
    {
        public string Title { get; set; } = string.Empty;
        public string? ThumbnailUrl { get; set; }
        public string? StreamUrl { get; set; }
    }

    public class YouTubeDownloadInfo
    {
        public string Title { get; set; } = string.Empty;
        public string Extension { get; set; } = "mp4";
        public string Quality { get; set; } = string.Empty;
    }

    /// <summary>
    /// YouTube의 익명 봇 차단(LOGIN_REQUIRED / UNPLAYABLE)을 우회하기 위해
    /// Embed 페이지의 encryptedHostFlags 토큰과 VISIONOS(1.02) / IOS_PRODUCER Innertube 클라이언트를 결합하는 핸들러
    /// </summary>
    internal sealed class YouTubeBypassHttpHandler : DelegatingHandler
    {
        internal const string StreamUserAgent =
            "Mozilla/5.0 (Macintosh; Intel Mac OS X 15_7_3) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/26.0 Safari/605.1.15";

        internal const string IosProducerUserAgent =
            "com.google.ios.youtubeproducer/0.147.945 (iPhone16,2; U; CPU iOS 18_3_2 like Mac OS X;)";

        private readonly HttpClient _internalHttp;
        private readonly ConcurrentDictionary<string, (int Sts, string? VisitorData, string? EncryptedHostFlags, DateTime FetchedAt)> _embedCache = new();

        public YouTubeBypassHttpHandler()
            : base(new HttpClientHandler
            {
                UseCookies = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            })
        {
            _internalHttp = new HttpClient(new HttpClientHandler
            {
                UseCookies = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            });
        }

        internal static string GetStreamUserAgentForUrl(string url)
        {
            if (url.Contains("c=IOS_PRODUCER", StringComparison.OrdinalIgnoreCase))
            {
                return IosProducerUserAgent;
            }
            return StreamUserAgent;
        }

        private async Task<(int Sts, string? VisitorData, string? EncryptedHostFlags)> GetEmbedTokensAsync(string videoId, CancellationToken ct)
        {
            if (_embedCache.TryGetValue(videoId, out var cached) &&
                (DateTime.UtcNow - cached.FetchedAt).TotalMinutes < 15)
            {
                return (cached.Sts, cached.VisitorData, cached.EncryptedHostFlags);
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://www.youtube.com/embed/{videoId}?autoplay=1");
            req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            req.Headers.Add("Referer", "https://www.youtube.com/");
            using var res = await _internalHttp.SendAsync(req, ct);
            var html = await res.Content.ReadAsStringAsync(ct);

            var stsMatch = Regex.Match(html, @"""STS""\s*:\s*(\d+)");
            int sts = stsMatch.Success && int.TryParse(stsMatch.Groups[1].Value, out int parsedSts) ? parsedSts : 20050;
            var vdMatch = Regex.Match(html, @"""VISITOR_DATA""\s*:\s*""([^""]+)""");
            string? vd = vdMatch.Success ? vdMatch.Groups[1].Value : null;
            var eptMatch = Regex.Match(html, @"""encryptedHostFlags""\s*:\s*""([^""]+)""");
            string? ehf = eptMatch.Success ? eptMatch.Groups[1].Value : null;

            if (!string.IsNullOrEmpty(ehf))
            {
                _embedCache[videoId] = (sts, vd, ehf, DateTime.UtcNow);
            }

            return (sts, vd, ehf);
        }

        private static bool IsPlayableResponse(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (!root.TryGetProperty("playabilityStatus", out var ps) ||
                    !ps.TryGetProperty("status", out var statusEl) ||
                    !string.Equals(statusEl.GetString(), "OK", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                return root.TryGetProperty("streamingData", out _);
            }
            catch
            {
                return false;
            }
        }

        private async Task<string> PostPlayerRequestAsync(
            string videoId,
            object payload,
            string userAgent,
            string clientNameId,
            string clientVersion,
            CancellationToken ct)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://www.youtube.com/youtubei/v1/player?prettyPrint=false");
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            req.Headers.UserAgent.ParseAdd(userAgent);
            req.Headers.Add("Origin", "https://www.youtube.com");
            req.Headers.Add("Referer", $"https://www.youtube.com/embed/{videoId}");
            req.Headers.Add("X-YouTube-Client-Name", clientNameId);
            req.Headers.Add("X-YouTube-Client-Version", clientVersion);
            using var res = await _internalHttp.SendAsync(req, ct);
            return await res.Content.ReadAsStringAsync(ct);
        }

        private async Task<string> FetchPlayerJsonAsync(string videoId, CancellationToken ct)
        {
            var tokens = await GetEmbedTokensAsync(videoId, ct);

            // 1. Primary: VISIONOS 1.02 + encryptedHostFlags (직접 URL, 최대 4K 적응형 + HLS 제공, 206 응답)
            var visionOsPayload = new
            {
                videoId = videoId,
                context = new
                {
                    client = new
                    {
                        clientName = "VISIONOS",
                        clientVersion = "1.02",
                        deviceMake = "Apple",
                        deviceModel = "RealityDevice17,1",
                        userAgent = StreamUserAgent,
                        osName = "visionOS",
                        osVersion = "26.5.23O471",
                        hl = "en",
                        timeZone = "UTC",
                        utcOffsetMinutes = 0,
                        visitorData = tokens.VisitorData
                    }
                },
                playbackContext = new
                {
                    contentPlaybackContext = new
                    {
                        signatureTimestamp = tokens.Sts,
                        encryptedHostFlags = tokens.EncryptedHostFlags
                    }
                }
            };

            string visionOsJson = await PostPlayerRequestAsync(
                videoId, visionOsPayload, StreamUserAgent, "101", "1.02", ct);
            if (IsPlayableResponse(visionOsJson))
            {
                return visionOsJson;
            }

            // 2. Fallback: IOS_PRODUCER 0.147.945 + encryptedHostFlags (H.264 + AAC 스트림)
            var iosProducerPayload = new
            {
                videoId = videoId,
                context = new
                {
                    client = new
                    {
                        clientName = "IOS_PRODUCER",
                        clientVersion = "0.147.945",
                        deviceMake = "Apple",
                        deviceModel = "iPhone16,2",
                        userAgent = IosProducerUserAgent,
                        osName = "iPhone",
                        osVersion = "18.3.2.22D82",
                        hl = "en",
                        timeZone = "UTC",
                        utcOffsetMinutes = 0,
                        visitorData = tokens.VisitorData
                    }
                },
                playbackContext = new
                {
                    contentPlaybackContext = new
                    {
                        signatureTimestamp = tokens.Sts,
                        encryptedHostFlags = tokens.EncryptedHostFlags
                    }
                }
            };

            string iosProducerJson = await PostPlayerRequestAsync(
                videoId, iosProducerPayload, IosProducerUserAgent, "92", "0.147.945", ct);
            return IsPlayableResponse(iosProducerJson) ? iosProducerJson : visionOsJson;
        }

        private static string ReplacePlayerResponseInHtml(string html, string videoId, string playerJson)
        {
            const string marker = "var ytInitialPlayerResponse = ";
            int start = html.IndexOf(marker, StringComparison.Ordinal);
            if (start >= 0)
            {
                int jsonStart = start + marker.Length;
                int braceStart = html.IndexOf('{', jsonStart);
                if (braceStart >= 0 && braceStart - jsonStart < 10)
                {
                    int depth = 0;
                    bool inString = false;
                    bool escaped = false;
                    for (int i = braceStart; i < html.Length; i++)
                    {
                        char c = html[i];
                        if (inString)
                        {
                            if (escaped) escaped = false;
                            else if (c == '\\') escaped = true;
                            else if (c == '"') inString = false;
                        }
                        else
                        {
                            if (c == '"') inString = true;
                            else if (c == '{') depth++;
                            else if (c == '}')
                            {
                                depth--;
                                if (depth == 0)
                                {
                                    return html.Substring(0, jsonStart) + playerJson + html.Substring(i + 1);
                                }
                            }
                        }
                    }
                }
            }

            return $"<!DOCTYPE html><html><head><meta property=\"og:url\" content=\"https://www.youtube.com/watch?v={videoId}\" /></head><body><div id=\"player\"></div><script>var ytInitialPlayerResponse = {playerJson};</script></body></html>";
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri;
            if (uri != null)
            {
                // 1. Watch 페이지 요청(/watch?v=...)에서 LOGIN_REQUIRED 봇 차단이 걸리면 정상 PlayerResponse를 주입
                if (uri.Host.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(uri.AbsolutePath, "/watch", StringComparison.OrdinalIgnoreCase))
                {
                    var res = await base.SendAsync(request, cancellationToken);
                    var html = await res.Content.ReadAsStringAsync(cancellationToken);
                    if (html.Contains(@"""LOGIN_REQUIRED""", StringComparison.Ordinal) ||
                        html.Contains(@"""UNPLAYABLE""", StringComparison.Ordinal))
                    {
                        var vidMatch = Regex.Match(uri.Query, @"[?&]v=([^&]+)");
                        if (vidMatch.Success)
                        {
                            string videoId = vidMatch.Groups[1].Value;
                            string playerJson = await FetchPlayerJsonAsync(videoId, cancellationToken);
                            string patchedHtml = ReplacePlayerResponseInHtml(html, videoId, playerJson);
                            res.Content = new StringContent(patchedHtml, Encoding.UTF8, "text/html");
                            return res;
                        }
                    }

                    res.Content = new StringContent(html, Encoding.UTF8, "text/html");
                    return res;
                }

                // 2. /youtubei/v1/player 요청을 VISIONOS 1.02 + encryptedHostFlags 요청으로 대체
                if (uri.Host.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) &&
                    uri.AbsolutePath.StartsWith("/youtubei/v1/player", StringComparison.OrdinalIgnoreCase) &&
                    request.Method == HttpMethod.Post &&
                    request.Content != null)
                {
                    var bodyStr = await request.Content.ReadAsStringAsync(cancellationToken);
                    try
                    {
                        var node = JsonNode.Parse(bodyStr)?.AsObject();
                        var videoId = node?["videoId"]?.GetValue<string>();
                        if (!string.IsNullOrEmpty(videoId))
                        {
                            string playerJson = await FetchPlayerJsonAsync(videoId, cancellationToken);
                            return new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = new StringContent(playerJson, Encoding.UTF8, "application/json")
                            };
                        }
                    }
                    catch
                    {
                        // 파싱 실패 시 기본 경로로 폴백
                    }
                }

                // 3. googlevideo.com 스트림 다운로드 시 매칭되는 클라이언트 User-Agent를 사용해 403 방지
                if (uri.Host.Contains("googlevideo.com", StringComparison.OrdinalIgnoreCase))
                {
                    request.Headers.UserAgent.Clear();
                    request.Headers.UserAgent.ParseAdd(GetStreamUserAgentForUrl(uri.AbsoluteUri));
                }
            }

            return await base.SendAsync(request, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _internalHttp.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    public class YouTubeStreamingService
    {
        private readonly YoutubeClient _youtube;

        /// <summary>
        /// 마지막으로 추출된 오디오 전용 스트림 URL (adaptive 스트리밍 시 비디오와 별도로 디코더에 전달)
        /// </summary>
        public string? LastAudioUrl { get; private set; }

        public YouTubeStreamingService()
        {
            var httpClient = new HttpClient(new YouTubeBypassHttpHandler());
            _youtube = new YoutubeClient(httpClient);
        }

        public async Task<YouTubeStreamInfo> GetVideoInfoAsync(string url)
        {
            try
            {
                var video = await _youtube.Videos.GetAsync(url);
                var info = new YouTubeStreamInfo { Title = video.Title };

                var thumbnailUrl = video.Thumbnails.OrderByDescending(t => t.Resolution.Area).FirstOrDefault()?.Url;
                if (thumbnailUrl != null)
                {
                    info.ThumbnailUrl = thumbnailUrl.Replace(".webp", ".jpg").Replace("vi_webp", "vi");
                }
                
                return info;
            }
            catch (Exception ex)
            {
                Logger.Warn($"YoutubeExplode Videos.GetAsync failed for {url}, falling back to oEmbed: {ex.Message}");
                try
                {
                    var videoId = VideoId.Parse(url);
                    using var httpClient = new HttpClient();
                    string oembedUrl = $"https://www.youtube.com/oembed?url=https://www.youtube.com/watch?v={videoId.Value}&format=json";
                    string json = await httpClient.GetStringAsync(oembedUrl);
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;
                    string title = root.TryGetProperty("title", out var titleEl) && titleEl.ValueKind == JsonValueKind.String
                        ? titleEl.GetString() ?? url
                        : url;
                    string? thumb = root.TryGetProperty("thumbnail_url", out var thumbEl) && thumbEl.ValueKind == JsonValueKind.String
                        ? thumbEl.GetString()
                        : $"https://i.ytimg.com/vi/{videoId.Value}/hqdefault.jpg";

                    return new YouTubeStreamInfo
                    {
                        Title = title,
                        ThumbnailUrl = thumb
                    };
                }
                catch (Exception oembedEx)
                {
                    Logger.Error($"Failed to get YouTube video info (including oEmbed fallback) for {url}", oembedEx);
                    throw;
                }
            }
        }

        public async Task<string?> GetStreamUrlAsync(string url)
        {
            try
            {
                LastAudioUrl = null;
                var streamManifest = await _youtube.Videos.Streams.GetManifestAsync(url);
                
                // Prefer muxed streams for live playback stability. Adaptive video-only URLs can fail independently,
                // leaving the separate audio stream playing with no rendered video.
                var muxedStreamInfo = streamManifest.GetMuxedStreams()
                    .Where(s => s.VideoQuality.MaxHeight <= 1080)
                    .OrderByDescending(s => s.VideoQuality)
                    .FirstOrDefault() ??
                    streamManifest.GetMuxedStreams()
                        .OrderByDescending(s => s.VideoQuality)
                        .FirstOrDefault();

                if (muxedStreamInfo != null)
                {
                    Logger.Info($"YouTube muxed playback: video={muxedStreamInfo.VideoQuality} ({muxedStreamInfo.Container.Name}), bitrate={muxedStreamInfo.Bitrate}");
                    return muxedStreamInfo.Url;
                }

                // Fallback to adaptive only when no muxed stream is available.
                // Prefer H.264 (avc1) video + MP4 (AAC) audio for fast HTTP startup and reliable D3D11VA decoding.
                var videoStreams = streamManifest.GetVideoOnlyStreams()
                    .Where(s => s.VideoQuality.MaxHeight <= 1080)
                    .OrderByDescending(s => s.VideoQuality)
                    .ToList();
                var videoStreamInfo = videoStreams
                    .FirstOrDefault(s => s.VideoCodec.StartsWith("avc", StringComparison.OrdinalIgnoreCase)) ??
                    videoStreams
                        .FirstOrDefault(s => string.Equals(s.Container.Name, "mp4", StringComparison.OrdinalIgnoreCase)) ??
                    videoStreams.FirstOrDefault();

                var audioStreams = streamManifest.GetAudioOnlyStreams()
                    .OrderByDescending(s => s.Bitrate)
                    .ToList();
                var audioStreamInfo = audioStreams
                    .FirstOrDefault(s => string.Equals(s.Container.Name, "mp4", StringComparison.OrdinalIgnoreCase)) ??
                    audioStreams.FirstOrDefault();

                if (videoStreamInfo != null && audioStreamInfo != null)
                {
                    // 비디오 URL을 직접 반환, 오디오 URL은 별도 프로퍼티로 저장
                    LastAudioUrl = audioStreamInfo.Url;
                    Logger.Info($"YouTube adaptive: video={videoStreamInfo.VideoQuality} ({videoStreamInfo.Container.Name}/{videoStreamInfo.VideoCodec}), audio={audioStreamInfo.Bitrate} ({audioStreamInfo.Container.Name}/{audioStreamInfo.AudioCodec})");
                    return videoStreamInfo.Url;
                }

                return null;
            }
            catch (Exception ex)
            {
                Logger.Error($"Failed to get YouTube stream URL for {url}", ex);
                throw;
            }
        }

        public async Task<string?> GetMuxedStreamUrlAsync(string url)
        {
            try
            {
                LastAudioUrl = null;
                var streamManifest = await _youtube.Videos.Streams.GetManifestAsync(url);

                var muxedStreamInfo = streamManifest.GetMuxedStreams()
                    .Where(s => s.VideoQuality.MaxHeight <= 480)
                    .OrderByDescending(s => s.VideoQuality)
                    .FirstOrDefault() ??
                    streamManifest.GetMuxedStreams()
                        .OrderBy(s => s.VideoQuality)
                        .FirstOrDefault();

                if (muxedStreamInfo != null)
                {
                    Logger.Info($"YouTube muxed seek fallback: video={muxedStreamInfo.VideoQuality} ({muxedStreamInfo.Container.Name}), bitrate={muxedStreamInfo.Bitrate}");
                    return muxedStreamInfo.Url;
                }

                return null;
            }
            catch (Exception ex)
            {
                Logger.Error($"Failed to get YouTube muxed stream URL for {url}", ex);
                throw;
            }
        }

        public async Task<YouTubeDownloadInfo?> GetBestDownloadInfoAsync(string url)
        {
            try
            {
                var videoInfo = await GetVideoInfoAsync(url);
                var streamManifest = await _youtube.Videos.Streams.GetManifestAsync(url);

                var videoStreamInfo = streamManifest.GetVideoOnlyStreams()
                    .Where(s => string.Equals(s.Container.Name, "mp4", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(s => s.VideoQuality)
                    .FirstOrDefault() ??
                    streamManifest.GetVideoOnlyStreams()
                        .OrderByDescending(s => s.VideoQuality)
                        .FirstOrDefault();
                var muxedStreamInfo = videoStreamInfo == null
                    ? streamManifest.GetMuxedStreams()
                        .OrderByDescending(s => s.VideoQuality)
                        .FirstOrDefault()
                    : null;
                string? quality = videoStreamInfo?.VideoQuality.ToString() ?? muxedStreamInfo?.VideoQuality.ToString();

                if (quality == null) return null;

                return new YouTubeDownloadInfo
                {
                    Title = SanitizeFileName(videoInfo.Title),
                    Extension = "mp4",
                    Quality = quality
                };
            }
            catch (Exception ex)
            {
                Logger.Error($"Failed to get YouTube download info for {url}", ex);
                throw;
            }
        }

        public async Task DownloadBestVideoAsync(string url, string outputPath, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            string ffmpegPath = await EnsureFFmpegCliAsync(cancellationToken);
            await _youtube.Videos.DownloadAsync(
                VideoId.Parse(url),
                outputPath,
                builder => builder
                    .SetFFmpegPath(ffmpegPath)
                    .SetContainer(Container.Mp4)
                    .SetPreset(ConversionPreset.UltraFast),
                progress,
                cancellationToken);
        }

        public static async Task<string> EnsureFFmpegCliAsync(CancellationToken cancellationToken = default)
        {
            string ffmpegDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "JonPlayer",
                "ffmpeg");
            string ffmpegPath = Path.Combine(ffmpegDirectory, "ffmpeg.exe");

            if (!File.Exists(ffmpegPath))
            {
                Directory.CreateDirectory(ffmpegDirectory);
                await FFmpegDownloader.GetLatestVersion(FFmpegVersion.Official, ffmpegDirectory);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(ffmpegPath))
            {
                throw new FileNotFoundException("FFmpeg CLI was not installed correctly.", ffmpegPath);
            }

            return ffmpegPath;
        }

        private static string SanitizeFileName(string fileName)
        {
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                fileName = fileName.Replace(c, '_');
            }

            return string.IsNullOrWhiteSpace(fileName) ? "youtube_video" : fileName.Trim();
        }

        public async Task<byte[]> DownloadThumbnailAsync(string thumbnailUrl)
        {
            try
            {
                using var httpClient = new HttpClient();
                return await httpClient.GetByteArrayAsync(thumbnailUrl);
            }
            catch (Exception ex)
            {
                Logger.Error($"Failed to download thumbnail from {thumbnailUrl}", ex);
                throw;
            }
        }

        public async Task FetchSubtitlesAsync(string url, SubtitleManager subtitleManager, CancellationToken ct)
        {
            try
            {
                var trackManifest = await _youtube.Videos.ClosedCaptions.GetManifestAsync(url);
                var trackInfo = trackManifest.Tracks.FirstOrDefault(t => t.Language.Code == "ko") ?? 
                                trackManifest.Tracks.FirstOrDefault(t => t.Language.Code == "en") ?? 
                                trackManifest.Tracks.FirstOrDefault();
                
                if (trackInfo != null)
                {
                    var track = await _youtube.Videos.ClosedCaptions.GetAsync(trackInfo, ct);
                    
                    // 스트리밍 시 자막이 2초 정도 늦게 나오는 현상 보정 (비디오 PTS 오프셋 등)
                    TimeSpan syncOffset = TimeSpan.FromSeconds(-2.0);
                    foreach (var caption in track.Captions)
                    {
                        var start = caption.Offset + syncOffset;
                        var end = caption.Offset + caption.Duration + syncOffset;
                        if (start < TimeSpan.Zero) start = TimeSpan.Zero;
                        if (end < TimeSpan.Zero) end = TimeSpan.Zero;
                        subtitleManager.AddSubtitle(start, end, caption.Text);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Expected cancellation
            }
            catch (Exception ex)
            {
                Logger.Error($"Failed to fetch subtitles for {url}", ex);
                throw;
            }
        }
    }
}
