using LamToanLop1.Models;
using Plugin.Maui.Audio;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Security.Cryptography;

namespace LamToanLop1.Services
{
	public sealed partial class GoogleTtsService : ITtsService, IDisposable
    {
        private static int Randomize(int baseValue, int range = 2 ) => baseValue + System.Random.Shared.Next(-range, range + 1);

        private readonly IAudioManager _audioManager;
		private IAudioPlayer? _player;
		private Stream? _stream;

        // Dùng cho Google Translate (Backup)
        private static readonly HttpClient _httpClient = new()
        {
            Timeout = TimeSpan.FromSeconds(10),
            DefaultRequestHeaders =
            {
                {"User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36" }
            }
        }; 

		// Khóa luồng để không bị chồng chéo giọng đọc
		private CancellationTokenSource? _speakCts;
		private readonly SemaphoreSlim _speakLock = new(1, 1);
        // Edge chỉ tải tuần tự 1 kết nối tại một thời điểm: mở nhiều WebSocket đồng thời làm server đóng kết nối đột ngột.
        private static readonly SemaphoreSlim _edgeLock = new(1, 1);

        // Task để theo dõi việc đang phát nhạc (để hủy nhanh)
        private TaskCompletionSource<bool>? _playbackTcs;

        // CẤU HÌNH EDGE TTS (HOÀI MY)
        private const string VOICE_EDGE_NORTH_FEMALE = "vi-VN-HoaiMyNeural";
        private const string VOICE_EDGE_NORTH_MALE = "vi-VN-NamMinhNeural";
        private const string VOICE_VIETTEL_NORTH_FEMALE = "hn-quynhanh";
        private const string VOICE_VIETTEL_NORTH_MALE = "hn-thanhtung";
        private const string VOICE_VIETTEL_SOUTH_FEMALE = "hcm-diemmy";
        private const string VOICE_VIETTEL_SOUTH_MALE = "hcm-minhquan";
		// Token này giả lập trình duyệt Edge chính chủ
		// TrustedClientToken công khai của trình duyệt Edge (Microsoft phát hành công khai trong mọi bản cài Edge, không phải secret)
		private const string EDGE_CLIENT_ID = "6A5AA1D4EAFF4E9FB37E23D68491D6F4";
		private const string EDGE_URL = "wss://speech.platform.bing.com/consumer/speech/synthesize/readaloud/edge/v1";
		private const string EDGE_GEC_VERSION = "2-143.0.3650.96";
		private static readonly byte[] AudioDelimiter = System.Text.Encoding.UTF8.GetBytes("Path:audio\r\n");
        // Pref cache_ready gắn kèm CACHE_VERSION: bump version là preload chạy lại, không bị cờ cũ (true từ bản trước) chặn
        private const string PREF_NUMBER_CACHE_READY = "number_voice_cache_ready_" + CACHE_VERSION;
        private const string PREF_GAME_CACHE_READY = "game_voice_cache_ready_" + CACHE_VERSION;

        // Hardcode được chấp nhận (xem AGENTS.md mục 3): token dùng chung cho mọi bản cài,
        // để máy khách chỉ việc dùng sau khi build, không phải nhập/cấu hình gì.
        // Danh sách token Viettel xoay vòng: thêm token mới vào đây khi token cũ hết quota (app tự chuyển token kế tiếp khi gặp 403/429)
        private static readonly string[] VIETTEL_EMBEDDED_KEYS = { "f4a6505064c70eb599c69b69b977b13a" };
        private const string PREF_VIETTEL_TOKEN_INDEX = "viettel_token_index";

        // Hộp thoại chúc mừng hiển thị "GIỎI QUÁ!" + "Bé làm tốt lắm!" - đọc đúng nội dung hộp thoại
        public const string PRAISE_PHRASE = "Giỏi quá! Bé làm tốt lắm!";
        public const string WRONG_PHRASE = "Chưa đúng rồi, bé thử lại nhé!";
        public const string SKIP_PHRASE = "Mình chuyển câu khác nhé!";
       
        private EventHandler? _currentPlaybackHandler;

        // ── Lịch dọn cache định kỳ (tự chứa trong app, không dùng tool ngoài) ──
        private const string PREF_LAST_CACHE_MAINTENANCE = "last_cache_maintenance_utc";
        private const int CACHE_MAINTENANCE_INTERVAL_DAYS = 7;                // tối đa 1 lần / 7 ngày
        private const int CACHE_MAX_AGE_DAYS = 14;                            // MP3 cũ hơn 14 ngày → xóa
        private const long CACHE_SIZE_LIMIT_BYTES = 120L * 1024 * 1024;       // trần dung lượng 120 MB

        public GoogleTtsService(IAudioManager audioManager)
        {
            _audioManager = audioManager; // có thể null trên máy cũ -> xử lý silent
            // Chạy sau 3s trên threadpool, không block UI thread.
            _ = Task.Run(async () =>
            {
                await Task.Delay(3000);
                try { await RunScheduledCacheMaintenanceAsync(); } catch { }
            });
        }

        // Kiểm tra mốc lần dọn cuối; nếu tới hạn thì dọn và lưu mốc mới.
        private static async Task RunScheduledCacheMaintenanceAsync()
        {
            var lastRun = DateTime.MinValue;
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                var raw = Preferences.Get(PREF_LAST_CACHE_MAINTENANCE, "");
                if (!string.IsNullOrWhiteSpace(raw) && DateTime.TryParse(raw, out var parsed))
                    lastRun = parsed;
            });

            if ((DateTime.UtcNow - lastRun).TotalDays < CACHE_MAINTENANCE_INTERVAL_DAYS) return;

            var deleted = PerformCacheMaintenance();

            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                Preferences.Set(PREF_LAST_CACHE_MAINTENANCE, DateTime.UtcNow.ToString("o"));
                if (deleted)
                {
                    // Có file bị xóa → cho preload tải lại đúng file thiếu (giữ khả năng đọc offline)
                    Preferences.Set(PREF_GAME_CACHE_READY, false);
                    Preferences.Set(PREF_NUMBER_CACHE_READY, false);
                }
            });
        }

        // Dọn file tạm, MP3 quá hạn và ép dung lượng về dưới trần (xóa cũ nhất trước).
        private static bool PerformCacheMaintenance()
        {
            try
            {
                var cacheDir = FileSystem.CacheDirectory;
                if (string.IsNullOrEmpty(cacheDir) || !Directory.Exists(cacheDir)) return false;

                var dir = new DirectoryInfo(cacheDir);
                var deleted = false;

                // 1. File tạm do tải bị ngắt — luôn xóa
                foreach (var f in dir.EnumerateFiles("*.part").Concat(dir.EnumerateFiles("*.tmp")))
                {
                    try { f.Delete(); deleted = true; } catch { }
                }

                // 2. MP3 quá hạn (mốc mới nhất giữa access/write để tránh xóa nhầm file đang dùng)
                var cutoff = DateTime.Now.AddDays(-CACHE_MAX_AGE_DAYS);
                foreach (var f in dir.EnumerateFiles("*.mp3"))
                {
                    try
                    {
                        var stamp = f.LastAccessTime > f.LastWriteTime ? f.LastAccessTime : f.LastWriteTime;
                        if (stamp < cutoff) { f.Delete(); deleted = true; }
                    }
                    catch { }
                }

                // 3. Vượt trần dung lượng → xóa cũ nhất cho đến dưới trần
                var mp3 = dir.EnumerateFiles("*.mp3").OrderBy(f => f.LastWriteTime).ToList();
                var total = mp3.Sum(f => f.Length);
                foreach (var f in mp3)
                {
                    if (total <= CACHE_SIZE_LIMIT_BYTES) break;
                    try { total -= f.Length; f.Delete(); deleted = true; } catch { }
                }
                return deleted;
            }
            catch { return false; }
        }

        // Pre-cache toàn bộ số 0-100 để khi mất mạng vẫn đọc được
        public async Task PreCacheNumberVoicesAsync(
            IProgress<int>? progress = null,
            CancellationToken cancellationToken = default)
        {
            var numbers = Enumerable.Range(0, 101).Select(n => n.ToString()).ToList();
            await PreCacheVoicesAsync(numbers, PREF_NUMBER_CACHE_READY, progress, cancellationToken);
        }

        // Pre-cache TOÀN BỘ giọng đọc của game: số, con vật, mọi câu hỏi/đáp án, lời khen
        // Để khi mất mạng app vẫn đọc được hết
        public async Task PreCacheAllGameVoicesAsync(
            IProgress<int>? progress = null,
            CancellationToken cancellationToken = default)
        {
            var texts = BuildAllGameVoiceTexts();
            await PreCacheVoicesAsync(texts, PREF_GAME_CACHE_READY, progress, cancellationToken);
        }

        // Liệt kê mọi chuỗi mà app có thể đọc:
        // - Số, con vật, câu hỏi/đáp án, đồng hồ → tận dụng nguồn dữ liệu trong MathEngine
        // - Chỉ thêm phần nằm ngoài MathEngine (lời khen/phản hồi ở GamePage)
        private static List<string> BuildAllGameVoiceTexts()
        {
            var texts = GameData.GetAllSpokenTexts();

            // Phần nằm ngoài MathEngine: câu phản hồi duy nhất khi đúng/sai/bỏ qua
            texts.AddRange([
                PRAISE_PHRASE,
                WRONG_PHRASE,
                SKIP_PHRASE
            ]);

            return texts.Distinct().ToList();
        }

        private static async Task PreCacheVoicesAsync(
            IEnumerable<string> texts,
            string prefKey,
            IProgress<int>? progress = null,
            CancellationToken cancellationToken = default)
        {
            bool CacheReady = false;
            await MainThread.InvokeOnMainThreadAsync(() => {
                CacheReady = Preferences.Get(prefKey, false);
            });
            if(CacheReady) { progress?.Report(100); return; }

            try
            {
                if (Connectivity.Current.NetworkAccess != NetworkAccess.Internet) return;
            }
            catch { return; }

            var list = texts.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
            int completed = 0;
            using var semaphore = new SemaphoreSlim(3); // 3 luồng preload: Edge vẫn serialize qua _edgeLock riêng nên WebSocket không bị mở dồn dập; phần Viettel/Google song song giúp preload bớt chậm

            var tasks = list.Select(async name =>
            {
                await semaphore.WaitAsync(cancellationToken);
                try
                {
                    var path = GetCachePath(name);                 // giọng thật
                    var fallback = GetCachePath(name, natural: false); // giọng máy (dự phòng)
                    if (File.Exists(path)) return;                 // đã có giọng thật → không làm gì

                    // Ưu tiên TUYỆT ĐỐI giọng tự nhiên: Edge (neural) → Viettel.
                    // Chỉ khi cả 2 fail mới tải Google Dịch vào cache DỰ PHÒNG (không lẫn vào giọng thật).
                    bool ok = await DownloadEdgeTts(name, path, cancellationToken);
                    if (!ok) ok = await DownloadViettelTts(name, path, cancellationToken);
                    if (!ok && !File.Exists(fallback))
                    {
                        ok = await DownloadGoogleTts(name, fallback, cancellationToken);
                        if (!ok) ok = await DownloadGoogleTtsAlt(name, fallback, cancellationToken);
                    }
                }
                finally
                {
                    semaphore.Release();
                    // Chỉ báo tiến độ theo bước 5% để giảm dispatch lên UI thread (~20 lần thay vì ~950 lần)
                    var percent = Interlocked.Increment(ref completed) * 100 / list.Count;
                    if (percent % 5 == 0 || percent == 100) progress?.Report(percent);
                }
            });
            await Task.WhenAll(tasks);

            // Chỉ đánh dấu ready khi đủ file (thiếu file nào lần sau tải lại file đó)
            bool allExist = list.All(x => File.Exists(GetCachePath(x))); // chỉ đánh dấu xong khi đủ giọng thật; thiếu là lần sau preload tự tải lại phần còn thiếu
            if (allExist)
            {
                await MainThread.InvokeOnMainThreadAsync(() => {
                    Preferences.Set(prefKey, true);
                });
            }
        }

        private static bool IsValidCachedMp3(string path)
        {
            // Kiểm tra file cache MP3 trước khi phát — bỏ file hỏng/truncated
            // (tiếng rè / méo), tải lại từ mạng thay vì chơi mãi file lỗi.
            try
            {
                if (!File.Exists(path)) return false;
                var fi = new FileInfo(path);
                if (fi.Length < 1024) return false;

                byte[] head = new byte[10];
                using (var fs = File.OpenRead(path))
                {
                    int r = fs.Read(head, 0, head.Length);
                    if (r < 4) return false;
                    bool id3 = head[0] == 'I' && head[1] == 'D' && head[2] == '3';
                    bool sync = head[0] == 0xFF && (head[1] & 0xE0) == 0xE0;
                    if (!id3 && !sync) return false;

                    if (id3 && r >= 10)
                    {
                        long size = ((head[6] & 0x7FL) << 21) | ((head[7] & 0x7FL) << 14) | ((head[8] & 0x7FL) << 7) | (head[9] & 0x7FL);
                        if (size + 10 >= fi.Length) return false; // ID3v2 khai báo size lớn hơn file -> truncated
                    }

                    // Quét toàn cụm đầu file: cần >= 4 khung MPEG hợp lệ (sync + bitrate + sample rate)
                    fs.Position = 0;
                    byte[] buf = new byte[Math.Min(fi.Length, 512 * 1024)];
                    int read = fs.Read(buf, 0, buf.Length);
                    int hits = 0;
                    for (int i = 0; i < read - 4; i++)
                    {
                        if (buf[i] != 0xFF) continue;
                        if ((buf[i + 1] & 0xE0) != 0xE0) continue;
                        int bitrateIndex = (buf[i + 2] & 0xF0) >> 4;
                        int sampleRateIndex = (buf[i + 2] & 0x0C) >> 2;
                        if (bitrateIndex == 0 || bitrateIndex == 15) continue;
                        if (sampleRateIndex == 3) continue;
                        hits++;
                        if (hits >= 4) return true;
                    }
                    return false;
                }
            }
            catch
            {
                return false;
            }
        }

        public async Task SpeakAsync(string text)
		{
			if (string.IsNullOrWhiteSpace(text)) return;

            // Dừng ngay lập tức câu đang đọc dở (quan trọng nhất)
            // Việc này sẽ khiến Task PlayFile cũ bị hủy -> giải phóng _speakLock
            Stop();

            _speakCts = new CancellationTokenSource();
			var token = _speakCts.Token;

			// Chờ tối đa 2s để lấy quyền đọc (tránh treo app)
			if (!await _speakLock.WaitAsync(2000, token)) return;

			try
			{
                // Đọc lựa chọn giọng trước để khóa cache theo miền/giới tính
                string preferredVoice = "auto";
                await MainThread.InvokeOnMainThreadAsync(() => {
                    preferredVoice = Preferences.Get("preferred_voice", "auto");
                });
                // Giọng FPT đã bị gỡ (họ ngừng API cá nhân) → pref cũ "fpt" dùng auto
                if (preferredVoice == "fpt") preferredVoice = "auto";
                var (edgeVoice, viettelVoice, voiceKey) = ResolveVoice(preferredVoice);

                // Cache giọng thật (Edge/Viettel) được ƯU TIÊN; cache giọng máy chỉ là dự phòng.
                var cachePath = GetCachePath(text, natural: true, voiceKey: voiceKey);
                var fallbackPath = GetCachePath(text, natural: false);
                bool naturalExists = await Task.Run(() => IsValidCachedMp3(cachePath));
                bool fallbackExists = !naturalExists && await Task.Run(() => IsValidCachedMp3(fallbackPath));
                if (!naturalExists && File.Exists(cachePath))
                    try { File.Delete(cachePath); } catch { }
                if (!fallbackExists && File.Exists(fallbackPath))
                    try { File.Delete(fallbackPath); } catch { }

                string? playPath = naturalExists ? cachePath : (fallbackExists ? fallbackPath : null);

                bool hasInternet = false;
                try { hasInternet = Connectivity.Current.NetworkAccess == NetworkAccess.Internet; } catch { hasInternet = false; }
                bool usedEdgeTts = false;

                if ((playPath == null || (playPath == fallbackPath && preferredVoice != "google")) && hasInternet && preferredVoice != "android")
                {
                    // Chuỗi nguồn theo lựa chọn: giọng thật đúng miền/giới tính trước, Google chỉ dự phòng cuối.
                    // Đã có file dự phòng thì không tải lại Google (chỉ cố tải giọng thật).
                    // (FPT/Azure/Google Cloud đã gỡ: trả phí hoặc thẻ bị từ chối.)
                    bool success = false;
                    async Task<bool> TryEdge()
                    {
                        bool ok = await DownloadEdgeTts(text, cachePath, token, edgeVoice, maxAttempts: 1);
                        if (ok) usedEdgeTts = true;
                        return ok;
                    }
                    var attempts = new List<Func<Task<bool>>>();
                    if (preferredVoice == "google")
                    {
                        attempts.Add(() => DownloadGoogleTts(text, fallbackPath, token));
                        attempts.Add(TryEdge);
                        attempts.Add(() => DownloadViettelTts(text, cachePath, token, viettelVoice));
                        attempts.Add(() => DownloadGoogleTtsAlt(text, fallbackPath, token));
                    }
                    else if (preferredVoice == "viettel")
                    {
                        attempts.Add(() => DownloadViettelTts(text, cachePath, token, viettelVoice));
                        attempts.Add(TryEdge);
                        if (playPath == null) { attempts.Add(() => DownloadGoogleTts(text, fallbackPath, token)); attempts.Add(() => DownloadGoogleTtsAlt(text, fallbackPath, token)); }
                    }
                    else if (preferredVoice.StartsWith("south-"))
                    {
                        // Miền Nam: Edge không có giọng Nam -> Viettel (Diễm My/Minh Quân) trước, Edge HoaiMy chỉ dự phòng tự nhiên
                        attempts.Add(() => DownloadViettelTts(text, cachePath, token, viettelVoice));
                        attempts.Add(TryEdge);
                        if (playPath == null) { attempts.Add(() => DownloadGoogleTts(text, fallbackPath, token)); attempts.Add(() => DownloadGoogleTtsAlt(text, fallbackPath, token)); }
                    }
                    else
                    {
                        attempts.Add(TryEdge);
                        attempts.Add(() => DownloadViettelTts(text, cachePath, token, viettelVoice));
                        if (playPath == null) { attempts.Add(() => DownloadGoogleTts(text, fallbackPath, token)); attempts.Add(() => DownloadGoogleTtsAlt(text, fallbackPath, token)); }
                    }
                    foreach (var attempt in attempts)
                    {
                        success = await attempt();
                        if (success || token.IsCancellationRequested) break;
                    }
                    if (success) playPath = File.Exists(cachePath) ? cachePath : fallbackPath;
                }
                else if (playPath == cachePath)
                {
                    // Cache giọng thật: ước lượng nguồn theo kích thước (Edge 48k lớn hơn Viettel)
                    try { usedEdgeTts = new FileInfo(cachePath).Length > 8192; }
                    catch { usedEdgeTts = false; }
                }

                // Phát file giọng thật nếu có; chỉ dùng giọng máy khi hết cách.
                if (playPath != null && !token.IsCancellationRequested)
                {
                    Debug.WriteLine($"[TTS] pref={preferredVoice} natural={playPath == cachePath} edge={usedEdgeTts}");
                    float ttsVolume = usedEdgeTts ? 0.5f : 0.45f;
                    await PlayFile(playPath, token, ttsVolume);
                }
                else
                {
                    // ❌ Không có cache, không có internet hoặc tất cả HTTP sources đều fail
                    // → Dùng Android built-in TTS (miễn phí, không cần key, offline)
                    await SpeakAndroidTtsAsync(text, token);
                }
            }
            catch (OperationCanceledException) { /* Bỏ qua nếu bị hủy */ }
            catch (Exception ex)
			{
				System.Diagnostics.Debug.WriteLine($"Lỗi TTS: {ex.Message}");
			}
			finally
			{
                if (_speakLock.CurrentCount == 0) _speakLock.Release();
            }
		}

        // --- EDGE TTS (WEBSOCKET - GIỌNG HOÀI MY) ---
        // Map lựa chọn giọng (pref) -> giọng Edge + giọng Viettel + khóa cache theo miền/giới tính.
// Edge consumer chỉ có 2 giọng Việt (HoaiMy nữ, NamMinh nam) nên miền Nam lấy từ Viettel;
// Edge HoaiMy chỉ là dự phòng tự nhiên cho lựa chọn miền Nam khi Viettel lỗi.
        private static (string EdgeVoice, string ViettelVoice, string Key) ResolveVoice(string pref) => pref switch
        {
            "north-male" => (VOICE_EDGE_NORTH_MALE, VOICE_VIETTEL_NORTH_MALE, "north-male"),
            "south-female" => (VOICE_EDGE_NORTH_FEMALE, VOICE_VIETTEL_SOUTH_FEMALE, "south-female"),
            "south-male" => (VOICE_EDGE_NORTH_MALE, VOICE_VIETTEL_SOUTH_MALE, "south-male"),
            _ => (VOICE_EDGE_NORTH_FEMALE, VOICE_VIETTEL_NORTH_FEMALE, "north-female"),
        };

        // Edge hay đóng kết nối đột ngột khi mở nhiều WebSocket liên tục -> thử lại tối đa 3 lần
        private static async Task<bool> DownloadEdgeTts(string text, string filePath, CancellationToken token, string voiceName = VOICE_EDGE_NORTH_FEMALE, int maxAttempts = 3)
        {
            // Khóa theo từng lần thử (nhả ra khi backoff) để lượt đọc trực tiếp không bị chờ preload retry dài.
            // Lượt đọc trực tiếp truyền maxAttempts=1: chờ tối đa 1 lần Edge rồi chuyển
            // nguồn dự phòng ngay, tránh im lặng vài giây khi Edge đóng kết nối.
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                bool ok;
                try { await _edgeLock.WaitAsync(token); } catch (OperationCanceledException) { return false; }
                try { ok = await DownloadEdgeTtsOnce(text, filePath, token, voiceName); }
                finally { _edgeLock.Release(); }
                if (ok) return true;
                if (token.IsCancellationRequested) return false;
                try { await Task.Delay(500 * attempt, token); } catch (OperationCanceledException) { return false; }
            }
            return false;
        }

        private static async Task<bool> DownloadEdgeTtsOnce(string text, string filePath, CancellationToken token, string voiceName)
		{
			using var client = new ClientWebSocket();
			try
			{
				// Các Header này giúp "lách" qua tường lửa của Microsoft
				client.Options.SetRequestHeader("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Safari/537.36 Edg/143.0.0.0");
				client.Options.SetRequestHeader("Origin", "chrome-extension://jdiccldimpdaibmpdkjnbmckianbfold"); // ID của Extension Read Aloud
				client.Options.SetRequestHeader("Pragma", "no-cache");
				client.Options.SetRequestHeader("Cache-Control", "no-cache");

				string edgeUrl = EDGE_URL + "?TrustedClientToken=" + EDGE_CLIENT_ID + "&Sec-MS-GEC=" + GenerateSecMsGec(EDGE_CLIENT_ID) + "&Sec-MS-GEC-Version=" + EDGE_GEC_VERSION + "&ConnectionId=" + Guid.NewGuid().ToString();
				await client.ConnectAsync(new Uri(edgeUrl), token);

                // MP3 24kHz/96kbps: giọng neural tự nhiên, tỉ lệ 1:2 với mixer 48kHz của hầu hết máy thật, file nhẹ hơn 48kHz/192kbps
				string configMsg = "Content-Type:application/json; charset=utf-8\r\nPath:speech.config\r\n\r\n{\"context\":{\"synthesis\":{\"audio\":{\"metadataoptions\":{\"sentenceBoundaryEnabled\":\"false\",\"wordBoundaryEnabled\":\"false\"},\"outputFormat\":\"audio-24khz-96kbitrate-mono-mp3\"}}}}";
				await client.SendAsync(System.Text.Encoding.UTF8.GetBytes(configMsg), WebSocketMessageType.Text, true, token);

                // Gửi nội dung cần đọc (SSML)
                // Lưu ý: BuildNaturalSsmlText đã trả về các thẻ <prosody> riêng
                // nên KHÔNG bọc thêm prosody ở ngoài để tránh lồng/nhân đôi pitch-rate
                string ssml =
					$@"<speak version='1.0'
						xmlns='http://www.w3.org/2001/10/synthesis'
						xml:lang='vi-VN'>
						<voice name='{voiceName}'>
							{BuildNaturalSsmlText(text)}
						</voice>
					</speak>";

                string textMsg = $"X-RequestId:{Guid.NewGuid():N}\r\nContent-Type:application/ssml+xml\r\nPath:ssml\r\n\r\n{ssml}";
				await client.SendAsync(System.Text.Encoding.UTF8.GetBytes(textMsg), WebSocketMessageType.Text, true, token);

				// Nhận dữ liệu và ghi ra file - xử lý header tách gói
				// Ghi ra .part rồi rename atomically để tránh cache file dở dang (tiếng rè/méo)
				var tmpPath = filePath + ".part";
				using var fs = File.Create(tmpPath);
				var buffer = new byte[1024 * 16];
				var msgBuf = new MemoryStream();
				bool hasAudio = false;
				bool turnEnded = false;

				while (client.State == WebSocketState.Open && !token.IsCancellationRequested)
				{
					var result = await client.ReceiveAsync(new ArraySegment<byte>(buffer), token);
					if (result.MessageType == WebSocketMessageType.Close) break;
					if (result.Count == 0) continue;
					// Gom đủ fragment của 1 message rồi mới xử lý (server có thể chia message lớn hơn buffer)
					msgBuf.Write(buffer, 0, result.Count);
					if (!result.EndOfMessage) continue;
					var data = msgBuf.ToArray(); msgBuf.SetLength(0); msgBuf.Position = 0;

					string header = System.Text.Encoding.UTF8.GetString(data, 0, Math.Min(data.Length, 512));
					if (header.Contains("Path:audio"))
					{
						int delimIdx = data.AsSpan().IndexOf(AudioDelimiter); int headerEnd = delimIdx >= 0 ? delimIdx + AudioDelimiter.Length : -1;
						if (headerEnd > 0 && headerEnd < data.Length)
						{
							await fs.WriteAsync(data.AsMemory(headerEnd, data.Length - headerEnd), token);
							hasAudio = true;
						}
						else if (headerEnd == -1)
						{
							// Message audio thiếu delimiter -> bỏ qua message này
							continue;
						}
					}
					else if (header.Contains("Path:turn.end")) { turnEnded = true; break; }
					else if (header.Contains("Path:turn.start") || header.Contains("Path:response")) { /* metadata, bỏ qua */ }
					else
					{
						// Có thể là audio thuần không header (nếu header và audio gộp)
						if (data.Length > 100 && data[0] == 0xFF) // MP3 sync byte
						{
							await fs.WriteAsync(data.AsMemory(0, data.Length), token);
							hasAudio = true;
						}
					}
				}
                msgBuf.Dispose();
                await fs.FlushAsync(token);
                await fs.DisposeAsync();
                // Kiểm tra sức khỏe file (byte thật + kích thước tối thiểu)
                try
                {
                    var info = new FileInfo(tmpPath);
                    Debug.WriteLine($"[Edge] finalize hasAudio={hasAudio} turnEnd={turnEnded} len={(info.Exists ? info.Length : -1)}");
                    if (!hasAudio || !turnEnded || !info.Exists || info.Length < 1024)
                    {
                        try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                        return false;
                    }
                    File.Move(tmpPath, filePath, overwrite: true);
                }
                catch (Exception ex) { Debug.WriteLine($"[Edge] finalize fail: {ex.Message}"); try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { } return false; }
				return true;
			}
			catch (Exception ex)
			{
				System.Diagnostics.Debug.WriteLine($"Edge Error: {ex.Message}");
				// Xóa file rác nếu tải lỗi để lần sau tải lại
				try { if (File.Exists(filePath)) File.Delete(filePath); } catch { }
				try { var leftoverPart = filePath + ".part"; if (File.Exists(leftoverPart)) File.Delete(leftoverPart); } catch { }
				return false;
			}
		}

		// --- GOOGLE TRANSLATE (HTTP - BACKUP) ---
		private static async Task<bool> DownloadGoogleTts(string text, string filePath, CancellationToken token)
		{
			try
			{
				var url = $"https://translate.google.com/translate_tts?ie=UTF-8&q={System.Net.WebUtility.UrlEncode(text)}&tl=vi&client=tw-ob";
				var response = await _httpClient.GetAsync(url, token);
				if (response.IsSuccessStatusCode)
				{
					var data = await response.Content.ReadAsByteArrayAsync(token);
					// [FIX] Chỉ chấp nhận file MP3 thật (header ID3 hoặc sync byte 0xFF).
					// Khi Google trả về trang CAPTCHA/HTML (vẫn 200 OK), phải từ chối để
					// fallback sang Edge TTS, tránh lưu nhầm nội dung rác vào cache làm sai âm thanh.
					bool isMp3 = data.Length > 128
						&& ((data[0] == 'I' && data[1] == 'D' && data[2] == '3')
							|| (data[0] == 0xFF && (data[1] & 0xE0) == 0xE0));
					if (!isMp3) return false;

					// Ghi ra .part rồi rename atomic — tránh cache file dở dang (tiếng rè/méo)
				var tmpPath = filePath + ".part";
				await File.WriteAllBytesAsync(tmpPath, data, token);
				try { File.Move(tmpPath, filePath, overwrite: true); } catch { try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { } return false; }
					return true;
				}
			}
			catch { try { var leftoverPart = filePath + ".part"; if (File.Exists(leftoverPart)) File.Delete(leftoverPart); } catch { } }
			return false;
		}

		// --- VIETTEL AI TTS (HTTP - FREE TIER, CẦN API KEY) ---
		private static async Task<bool> DownloadViettelTts(string text, string filePath, CancellationToken token, string voiceId = VOICE_VIETTEL_NORTH_FEMALE, int attempt = 0)
		{
			try
			{
				string apiKey = "";
				string[] tokens = VIETTEL_EMBEDDED_KEYS;
				int tokenIndex = 0;
				await MainThread.InvokeOnMainThreadAsync(() => {
					string customKey = Preferences.Get("viettel_ai_api_key", "");
					if (!string.IsNullOrWhiteSpace(customKey)) tokens = new[] { customKey };
					tokenIndex = Preferences.Get(PREF_VIETTEL_TOKEN_INDEX, 0);
					if (tokenIndex < 0 || tokenIndex >= tokens.Length) tokenIndex = 0;
					apiKey = tokens[tokenIndex];
				});
				if (string.IsNullOrWhiteSpace(apiKey)) return false;

				// Endpoint mới theo tài liệu viettelai.vn (token nằm trong body, không phải header).
				// Dùng JsonSerializer để mã hóa đúng tiếng Việt (không UrlEncode trong JSON).
				var payload = new {
					text = text,
					voice = voiceId,
					speed = 1.0,
					tts_return_option = 3,
					token = apiKey,
					without_filter = false
				};
				var request = new HttpRequestMessage(HttpMethod.Post, "https://viettelai.vn/tts/speech_synthesis");
				request.Headers.TryAddWithoutValidation("accept", "*/*");
				request.Content = new StringContent(
					System.Text.Json.JsonSerializer.Serialize(payload),
					System.Text.Encoding.UTF8, "application/json");

				var response = await _httpClient.SendAsync(request, token);
				// Token hết quota/hết hạn (403/429) -> tự chuyển token kế tiếp trong danh sách xoay vòng
				if (!response.IsSuccessStatusCode && attempt + 1 < tokens.Length && ((int)response.StatusCode == 403 || (int)response.StatusCode == 429))
				{
					int nextIndex = (tokenIndex + 1) % tokens.Length;
					await MainThread.InvokeOnMainThreadAsync(() => Preferences.Set(PREF_VIETTEL_TOKEN_INDEX, nextIndex));
					return await DownloadViettelTts(text, filePath, token, voiceId, attempt + 1);
				}
				if (!response.IsSuccessStatusCode) return false;

				var data = await response.Content.ReadAsByteArrayAsync(token);
				if (data.Length < 1024) return false;

				bool isMp3 = data.Length > 128
					&& ((data[0] == 'I' && data[1] == 'D' && data[2] == '3')
						|| (data[0] == 0xFF && (data[1] & 0xE0) == 0xE0));
				if (!isMp3) return false;

				var tmpPath = filePath + ".part";
				await File.WriteAllBytesAsync(tmpPath, data, token);
				try { File.Move(tmpPath, filePath, overwrite: true); } catch { try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { } return false; }
				return true;
			}
			catch { try { var leftoverPart = filePath + ".part"; if (File.Exists(leftoverPart)) File.Delete(leftoverPart); } catch { } }
			return false;
		}

		// --- GOOGLE DỊCH — ENDPOINT PHỤ (translate.googleapis.com, client=gtx) ---
		// Miễn phí, KHÔNG cần key/thẻ. Dùng khi endpoint translate.google.com bị chặn/429.
		// Đã kiểm chứng trả MP3 thật (magic FF F3 84), cùng giọng với Google Dịch.
		private static async Task<bool> DownloadGoogleTtsAlt(string text, string filePath, CancellationToken token)
		{
			try
			{
				var url = $"https://translate.googleapis.com/translate_tts?ie=UTF-8&client=gtx&tl=vi&q={System.Net.WebUtility.UrlEncode(text)}";
				var response = await _httpClient.GetAsync(url, token);
				if (!response.IsSuccessStatusCode) return false;
				var data = await response.Content.ReadAsByteArrayAsync(token);
				return await SaveMp3CacheAsync(data, filePath, token);
			}
			catch { RemovePartFile(filePath); return false; }
		}

		// Lưu MP3 hợp lệ vào cache (ghi .part rồi rename atomic), tránh lưu nhầm HTML/CAPTCHA.
		private static async Task<bool> SaveMp3CacheAsync(byte[] data, string filePath, CancellationToken token)
		{
			bool isMp3 = data.Length > 128
				&& ((data[0] == 'I' && data[1] == 'D' && data[2] == '3')
					|| (data[0] == 0xFF && (data[1] & 0xE0) == 0xE0));
			if (!isMp3) return false;
			var tmpPath = filePath + ".part";
			try
			{
				await File.WriteAllBytesAsync(tmpPath, data, token);
				File.Move(tmpPath, filePath, overwrite: true);
				return true;
			}
			catch { RemovePartFile(filePath); return false; }
		}

		private static void RemovePartFile(string filePath)
		{
			try { var p = filePath + ".part"; if (File.Exists(p)) File.Delete(p); } catch { }
		}

        // --- DEVICE BUILT-IN TTS (MIỄN PHÍ, KHÔNG CẦN KEY, OFFLINE) ---
        // Fallback cuối cùng khi tất cả HTTP sources đều fail và không có cache.
        // Dùng Microsoft.Maui.Media.TextToSpeech (engine TTS sẵn có của thiết bị, tiếng Việt).
        // Chất lượng phụ thuộc TTS engine của từng máy nhưng miễn phí, khách chỉ việc dùng.
        private async Task<bool> SpeakAndroidTtsAsync(string text, CancellationToken token)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(text)) return false;

                // Tìm locale tiếng Việt từ thiết bị
                Microsoft.Maui.Media.Locale? viLocale = null;
                try
                {
                    var locales = await Microsoft.Maui.Media.TextToSpeech.Default.GetLocalesAsync();
                    viLocale = locales?.FirstOrDefault(l => l.Language?.StartsWith("vi") == true);
                }
                catch { }

                // MAUI Locale chỉ lấy được từ GetLocalesAsync (không tự tạo được):
                // máy không có giọng Việt thì im lặng ở khâu dự phòng này, thay vì
                // để null rồi máy đọc chữ Việt bằng giọng mặc định nước ngoài
                // (emulator en-US) — triệu chứng "lúc tiếng này lúc tiếng khác".
                if (viLocale == null)
                {
                    Debug.WriteLine("[TTS] android fallback: may khong co giong tieng Viet — bo qua");
                    return false;
                }
                Debug.WriteLine($"[TTS] android fallback locale={viLocale.Language}-{viLocale.Country}");
                var options = new Microsoft.Maui.Media.SpeechOptions
                {
                    Locale = viLocale,
                    Pitch = 1.0f,
                    Volume = 0.8f
                };

                await Microsoft.Maui.Media.TextToSpeech.Default.SpeakAsync(text, options, token);
                return true;
            }
            catch
            {
                return false;
            }
        }

        // --- CÁC HÀM BỔ TRỢ ---
        private static string BuildNaturalSsmlText(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return string.Empty;

            text = text.Trim();

            // ============================
            // CON SỐ (0-100) - đọc tự nhiên theo điệu tiếng Việt
            // ============================
            if (text.All(char.IsDigit))
            {
                return BuildNumberSsml(text);
            }

            // ============================
            // ĐỘNG VẬT (từ GameData)
            // ============================
            var animalName = NormalizeAnimalName(text);
            if (IsLikelyAnimalName(animalName))
            {
                // Giọng nhẹ nhàng, tự nhiên — để neural voice tự xử lý intonation
                return $"{animalName}<break time='200ms'/>";
            }

            // ============================
            // PHÉP TOÁN
            // ============================
            if (text.Contains('+') || text.Contains('-'))
            {
                return $"{text}<break time='300ms'/>";
            }

            // ============================
            // CÂU SẮP XẾP SỐ
            // ============================
            if (text.StartsWith("Sắp xếp các số từ", StringComparison.Ordinal))
            {
                int tu = text.IndexOf(" từ ", StringComparison.Ordinal);
                int den = text.IndexOf(" đến ", StringComparison.Ordinal);
                if (tu > 0 && den > tu)
                {
                    string from = text.Substring(tu + 4, den - tu - 4).Trim();
                    string to = text.Substring(den + 5).Trim();
                    return $"Sắp xếp các số từ {from} đến {to}<break time='300ms'/>";
                }
            }

            // ============================
            // CÂU HỎI
            // ============================
            if (text.EndsWith('?'))
            {
                return text; // Neural voice tự xử lý rising intonation cho câu hỏi
            }

            // ============================
            // CÂU KHEN (trả lời đúng)
            // ============================
            if (text.Contains("đúng") || text.Contains("giỏi") || text.Contains("tuyệt"))
            {
                return $"{text}<break time='200ms'/>";
            }

            // ============================
            // MẶC ĐỊNH
            // ============================
            return text;
        }

        // Đọc con số theo cách người Việt nói: "một trăm hai mươi ba"
        private static string BuildNumberSsml(string num)
        {
            if (!int.TryParse(num, out int n))
                return num;

            if (n == 0) return "không";

            var sb = new System.Text.StringBuilder();
            int hundred = n / 100;
            int remainder = n % 100;

            if (hundred > 0)
            {
                sb.Append(hundred == 1 ? "một trăm" : $"{GetDigitWord(hundred)} trăm");
                if (remainder > 0) sb.Append(", ");
            }

            if (remainder > 0)
            {
                if (remainder < 20)
                {
                    sb.Append(remainder switch
                    {
                        10 => "mười",
                        11 => "mười một",
                        12 => "mười hai",
                        13 => "mười ba",
                        14 => "mười bốn",
                        15 => "mười lăm",
                        _ => remainder.ToString()
                    });
                }
                else
                {
                    int tens = remainder / 10;
                    int ones = remainder % 10;

                    sb.Append(tens switch
                    {
                        2 => "hai mươi",
                        3 => "ba mươi",
                        4 => "bốn mươi",
                        5 => "năm mươi",
                        6 => "sáu mươi",
                        7 => "bảy mươi",
                        8 => "tám mươi",
                        9 => "chín mươi",
                        _ => ""
                    });
                    if (ones > 0)
                    {
                        sb.Append(" ");
                        sb.Append(ones switch
                        {
                            1 => "mốt",
                            5 => "lăm",
                            _ => GetDigitWord(ones)
                        });
                    }
                }
            }

            return sb.ToString();
        }

        private static string GetDigitWord(int d) => d switch
        {
            1 => "một", 2 => "hai", 3 => "ba", 4 => "bốn", 5 => "năm",
            6 => "sáu", 7 => "bảy", 8 => "tám", 9 => "chín",
            _ => ""
        };


        private static string NormalizeAnimalName(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return string.Empty;

            text = text.Trim();

            if (text.StartsWith("Con ", StringComparison.OrdinalIgnoreCase))
            {
                return text[4..].Trim();
            }

            return text;
        }

        private static bool IsLikelyAnimalName(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return false;

            // Tên động vật thường:
            // - Viết hoa chữ cái đầu
            // - Không quá dài
            return char.IsUpper(text[0]) && text.Split(' ').Length <= 4;
        }

        // Sec-MS-GEC v2: token bắt buộc của Edge TTS hiện tại, thiếu sẽ bị server trả 403.
// Thuật toán đối chiếu từ phân tích của msedge-tts / rany2 edge-tts (đã kiểm chứng tải được giọng Việt).
        private static string GenerateSecMsGec(string token)
        {
            long ticks = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 11644473600L;
            long rounded = ticks - (ticks % 300);
            long windowsTicks = rounded * 10000000L;
            byte[] message = System.Text.Encoding.UTF8.GetBytes(
                "Copyright (C) Microsoft Corporation. All rights reserved." + windowsTicks.ToString() + token);
            byte[] digest = System.Security.Cryptography.SHA256.HashData(message);
            byte[] checksum = Cs64(message, digest);
            return Convert.ToHexString(checksum) + "-" + Convert.ToHexString(digest);
        }

        private static byte[] Cs64(byte[] message, byte[] digest)
        {
            uint firstKey = BitConverter.ToUInt32(digest, 0) | 1u;
            uint secondKey = BitConverter.ToUInt32(digest, 4) | 1u;
            int paddedLen = ((message.Length + 7) / 8) * 8;
            byte[] padded = new byte[paddedLen];
            Array.Copy(message, padded, message.Length);
            uint swapSum = 0, lastSwap = 0, mix = 0, mixSum = 0;
            unchecked
            {
                for (int off = 0; off < paddedLen; off += 8)
                {
                    uint firstWord = BitConverter.ToUInt32(padded, off);
                    uint secondWord = BitConverter.ToUInt32(padded, off + 4);
                    uint firstSwap = SwapTerm(firstWord, firstKey, 0xEF0569FB, 0x76F50F34, 0xC3EFEA97);
                    lastSwap = SwapTerm(secondWord, secondKey, 0xC31713DB, 0x1881CE3C, 0x35BD1EC9);
                    swapSum += firstSwap + lastSwap;
                    mix = SwapAndMultiply((mix + firstWord) * firstKey, 0xCF98B111, 0x87085B9F, 0x12CEB96D, 0x257E1D83);
                    mixSum += mix;
                    mix = SwapAndMultiply((mix + secondWord) * secondKey, 0xA27416F5, 0xD38396FF, 0x7C932B89, 0xBFA49F69);
                    mixSum += mix;
                }
            }
            byte[] result = new byte[8];
            BitConverter.GetBytes(lastSwap ^ mix).CopyTo(result, 0);
            BitConverter.GetBytes(swapSum ^ mixSum).CopyTo(result, 4);
            return result;
        }

        private static uint SwapTerm(uint word, uint key, uint swappedWord, uint swappedSum, uint swappedProduct)
        {
            unchecked
            {
                uint sum = word * key + SwapHalves(word) * swappedWord;
                uint product = SwapHalves(sum) * swappedSum;
                return SwapHalves(product) * swappedProduct + product;
            }
        }

        private static uint SwapAndMultiply(uint value, params uint[] multipliers)
        {
            unchecked
            {
                foreach (uint m in multipliers) value = SwapHalves(value) * m;
                return value;
            }
        }

        private static uint SwapHalves(uint v) => (v << 16) | (v >> 16);


        private async Task PlayFile(string path, CancellationToken token, float volume = 0.6f)
        {
            // Nếu máy cũ không có AudioManager thì bỏ qua phát tiếng (không crash)
            if (_audioManager == null)
            {
                Debug.WriteLine("[TTS] AudioManager null -> skip PlayFile");
                return;
            }
            _playbackTcs = new TaskCompletionSource<bool>();

            // Đăng ký hủy: Nếu token bị cancel (do gọi Stop), ta set luôn kết quả để thoát hàm này
            using var reg = token.Register(() => _playbackTcs.TrySetCanceled());

            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                try
                {
                    // Kiểm tra lại lần cuối xem lệnh hủy đã đến chưa
                    if (token.IsCancellationRequested)
                    {
                        _playbackTcs.TrySetCanceled();
                        return;
                    }

                    CleanupPlayer();

                    // Truyền thẳng đường dẫn file cho Android MediaPlayer (không qua Stream)
                    // để tránh một lớp copy/decoded trung gian của plugin gây méo tiếng.
                    try { _player = _audioManager.CreatePlayer(path); }
                    catch (Exception ex) { Debug.WriteLine($"[TTS] CreatePlayer failed: {ex.Message}"); _playbackTcs.TrySetResult(false); return; }
                    if (_player == null) { _playbackTcs.TrySetResult(false); return; }
                    try { _player.Volume = volume; } catch { }

                    // LƯU HANDLER VÀ SUBSCRIBE
                    _currentPlaybackHandler = OnPlaybackEnded;
                    _player.PlaybackEnded += _currentPlaybackHandler;

                    _player.Play();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"PlayFile Error: {ex.Message}");
                    _playbackTcs.TrySetResult(false);
                }
            });

            // Chờ cho đến khi phát xong HOẶC bị hủy
            await _playbackTcs.Task;
        }

        private void CleanupPlayer()
        {
            if (_player == null) return;

            try
            {
                // 1. Unsubscribe event TRƯỚC
                if (_currentPlaybackHandler != null)
                {
                    _player.PlaybackEnded -= _currentPlaybackHandler;
                    _currentPlaybackHandler = null;
                }

                // 2. Stop nếu đang play
                if (_player.IsPlaying)
                {
                    _player.Stop();
                }

                // 3. Dispose
                _player.Dispose();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"CleanupPlayer Error: {ex.Message}");
            }
            finally
            {
                _player = null; // Luôn set null
            }
        }

        // ⭐ Phiên bản cache: đổi khi thay đổi giọng/SSML để ép tải lại giọng mới
        // v10: Edge phát 24kHz/96kbps + Sec-MS-GEC v2 (thay 48kHz/192kbps của v9).
        // Đổi version để ép tải lại toàn bộ giọng bằng format mới, không dùng cache 48kHz cũ.
// v9: tách cache theo CHẤT LƯỢNG GIỌNG — cache giọng thật (Edge/Viettel) không bị lẫn với cache giọng máy (Google Dịch).
        private const string CACHE_VERSION = "v12-regional-voices";

        // natural=true  → <hash>.mp3    (Edge/Viettel — giọng neural tự nhiên)
        // natural=false → <hash>_fb.mp3 (Google Dịch — chỉ dùng khi các nguồn thật fail)
        private static string GetCachePath(string text, bool natural = true, string voiceKey = "north-female")
		{
			var hash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(CACHE_VERSION + "|" + (natural ? voiceKey : "fallback") + "|" + text)));
			var cacheDir = FileSystem.CacheDirectory;
			if (string.IsNullOrEmpty(cacheDir))
			{
				try { cacheDir = Path.GetTempPath(); } catch { cacheDir = "/tmp"; }
				try { Directory.CreateDirectory(cacheDir); } catch { }
			}
			return Path.Combine(cacheDir, natural ? $"{hash}.mp3" : $"{hash}_fb.mp3");
		}

        public void Stop()
        {
            try
            {
                // Hủy token để ngắt việc tải / chờ
                _speakCts?.Cancel();
                _speakCts?.Dispose();
                _speakCts = null;

                // Ngắt Task đang chờ phát nhạc
                _playbackTcs?.TrySetCanceled();

                // DÙNG HÀM CLEANUP CHUNG
                CleanupPlayer();

                if (_stream != null)
                {
                    try
                    {
                        _stream?.Dispose();
                    }catch { /* Ignore */ }
                    _stream = null;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Stop Error: {ex.Message}");
            }
        }

        private void OnPlaybackEnded(object? sender, EventArgs e)
        {
            if (_player != null && _currentPlaybackHandler != null)
            {
                _player.PlaybackEnded -= _currentPlaybackHandler;
                _currentPlaybackHandler = null;
            }

            _playbackTcs?.TrySetResult(true);
        }

        public void Dispose()
		{
			Stop();
			_speakLock.Dispose();

            // CLEANUP LẦN CUỐI
            CleanupPlayer();

            if (_stream != null)
            {
                try { _stream.Dispose(); } catch { }
                _stream = null;
            }
        }
    }
}
