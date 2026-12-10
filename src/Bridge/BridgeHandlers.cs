using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AQRLiteHelper.Overlay;

namespace AQRLiteHelper.Bridge
{
    internal sealed class BridgeHandlers
    {
        private readonly BridgeRequestQueue _queue;
        private readonly SseEventHub _events;
        private int _busy;

        public BridgeHandlers(BridgeRequestQueue queue, SseEventHub events)
        {
            _queue = queue;
            _events = events;
        }

        public bool IsBusy => Volatile.Read(ref _busy) == 1;

        public HealthResponse BuildHealth(int port)
        {
            var scene = string.Empty;
            var editorReady = false;

            try
            {
                scene = ADOBase.sceneName ?? string.Empty;
                editorReady = ADOBase.isLevelEditor;
            }
            catch
            {
                // The game may still be initializing its first scene.
            }

            return new HealthResponse
            {
                connected = true,
                modVersion = Main.Mod?.Info.Version ?? "unknown",
                port = port,
                scene = scene,
                editorReady = editorReady,
                busy = IsBusy
            };
        }

        public async Task<BridgeResult> HandleOpenLevelAsync(string body)
        {
            if (!BridgeJson.TryDeserializeOpenLevel(body, out var request) || request == null)
            {
                return BridgeResult.BadRequest("INVALID_REQUEST", "请求格式无效。");
            }

            if (request.levelId <= 0 || string.IsNullOrWhiteSpace(request.downloadUrl))
            {
                return BridgeResult.BadRequest("INVALID_REQUEST", "关卡 ID 或下载地址无效。");
            }

            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            {
                return BridgeResult.Conflict("BUSY", "已有谱面正在下载、打开或等待在游戏中选择，请稍后重试。");
            }

            // Set when the busy flag is handed to an in-game LevelSelection, which releases it.
            var busyHandedOff = false;
            var requestId = Guid.NewGuid().ToString("N");
            var fileName = string.IsNullOrWhiteSpace(request.fileName)
                ? $"level_{request.levelId}.zip"
                : request.fileName;
            Main.Mod?.Logger.Log($"收到打开请求：关卡 {request.levelId}（{fileName}）");
            DownloadOverlayState.Begin(requestId, request.levelId, Path.GetFileNameWithoutExtension(fileName));
            _ = LevelInfoClient.LoadIntoOverlayAsync(requestId, request.levelId);
            PublishProgress(requestId, request.levelId, "preparing", 0L, -1L, "正在准备下载。");

            try
            {
                if (!Main.Settings.TryPrepareDownloadDirectory(out var directory))
                {
                    PublishProgress(requestId, request.levelId, "error", 0L, -1L, "谱面保存目录不可用。");
                    return BridgeResult.BadRequest(
                        "DOWNLOAD_DIRECTORY_INVALID",
                        "谱面保存目录不可用，请在 Mod 设置中重新选择。",
                        requestId);
                }

                // Reuse a previous download when the server still has the same file (same
                // ETag and size); if the server cannot be reached, fall back to the local copy.
                RemoteFileInfo? remote = null;
                var offline = false;
                var cached = Main.Settings.ReuseDownloadedLevels ? DownloadCache.Find(directory, request.levelId) : null;
                if (Main.Settings.ReuseDownloadedLevels)
                {
                    try
                    {
                        remote = await AssetDownloader.ProbeAsync(request.downloadUrl, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        offline = true;
                        Main.Mod?.Logger.Warning($"无法检查关卡 {request.levelId} 是否有更新：{ex.Message}");
                    }
                }

                string archivePath;
                string extractingMessage;
                if (cached != null && (offline || (remote != null && remote.ETag == cached.ETag && remote.Size == cached.Size)))
                {
                    archivePath = cached.ArchivePath;
                    extractingMessage = offline ? "无法检查更新，使用本地版本，正在解压…" : "本地已是最新版本，正在解压…";
                    Main.Mod?.Logger.Log($"关卡 {request.levelId} 使用本地已下载的文件{(offline ? "（无法检查更新）" : "（与服务器一致）")}：{archivePath}");
                    PublishProgress(requestId, request.levelId, "preparing", 0L, -1L,
                        offline ? "无法连接服务器检查更新，使用本地已下载的版本。" : "本地已是最新版本，跳过下载。");
                }
                else
                {
                    var lastPercentage = -1;
                    var lastReportAt = DateTime.MinValue;
                    var download = await AssetDownloader.DownloadAsync(
                        request.downloadUrl,
                        directory,
                        fileName,
                        Main.Settings.EffectiveDownloadConnections,
                        CancellationToken.None,
                        (loaded, total) =>
                        {
                            var percentage = CalculatePercentage(loaded, total);
                            var now = DateTime.UtcNow;
                            var shouldReport = loaded == 0L
                                || (percentage >= 0 && percentage != lastPercentage)
                                || now - lastReportAt >= TimeSpan.FromMilliseconds(100);
                            if (!shouldReport)
                            {
                                return;
                            }

                            lastPercentage = percentage;
                            lastReportAt = now;
                            PublishProgress(
                                requestId,
                                request.levelId,
                                "downloading",
                                loaded,
                                total,
                                "正在下载谱面。");
                        }).ConfigureAwait(false);
                    if (!download.Success)
                    {
                        Main.Mod?.Logger.Error($"关卡 {request.levelId} 下载失败：{download.Message}");
                        PublishProgress(requestId, request.levelId, "error", 0L, -1L, download.Message);
                        return BridgeResult.Error("DOWNLOAD_FAILED", $"谱面下载失败：{download.Message}", requestId);
                    }

                    archivePath = download.Path;
                    extractingMessage = "正在解压谱面…";
                    if (remote != null && !string.IsNullOrEmpty(remote.ETag) && new FileInfo(archivePath).Length == remote.Size)
                    {
                        DownloadCache.Record(directory, request.levelId, archivePath, remote);
                    }
                }

                DownloadOverlayState.Update(requestId, s => s.With(phase: OverlayPhase.Extracting, message: extractingMessage));
                var extracted = LevelArchiveExtractor.ExtractLevel(archivePath);
                if (!extracted.Success)
                {
                    Main.Mod?.Logger.Error($"关卡 {request.levelId} 解包失败：{extracted.Message}");
                    PublishProgress(requestId, request.levelId, "error", 0L, -1L, extracted.Message);
                    return BridgeResult.Error(
                        "LEVEL_FILE_NOT_FOUND",
                        $"谱面解包失败：{extracted.Message}",
                        requestId);
                }

                var candidates = extracted.Candidates;
                if (candidates.Count > 1)
                {
                    Main.Mod?.Logger.Log($"关卡 {request.levelId} 有 {candidates.Count} 个谱面文件："
                        + string.Join("，", candidates.Select(c => $"{c.RelativePath}（{c.Size} 字节）")));
                }

                if (candidates.Count > 1 && Main.Settings.ChooseLevelManually && DownloadOverlay.IsInstalled)
                {
                    // The browser request ends here; the in-game picker opens the chosen file
                    // and keeps this request busy until the player chooses or cancels.
                    const string selectMessage = "谱面已下载，请在游戏中选择要打开的谱面。";
                    var levelId = request.levelId;
                    var selection = new LevelSelection(requestId, levelId, candidates, (state, message) =>
                    {
                        try
                        {
                            PublishProgress(requestId, levelId, state, 1L, 1L, message);
                        }
                        finally
                        {
                            Volatile.Write(ref _busy, 0);
                        }
                    });
                    DownloadOverlayState.Update(requestId, s => s.With(candidates: candidates, selection: selection));
                    PublishProgress(requestId, levelId, "selecting", 1L, 1L, selectMessage);
                    busyHandedOff = true;
                    return new BridgeResult(200, BridgeResponse.Ok(selectMessage, "selecting", requestId));
                }

                var levelPath = candidates[0].Path;
                DownloadOverlayState.Update(requestId, s => s.With(levelPath: levelPath));
                PublishProgress(requestId, request.levelId, "opening", 1L, 1L, "下载完成，正在打开谱面。");
                var result = await _queue.Enqueue(() => OpenLevelSafely(levelPath, request.levelId)).ConfigureAwait(false);
                result.requestId = requestId;
                PublishProgress(
                    requestId,
                    request.levelId,
                    result.success ? "success" : "error",
                    1L,
                    1L,
                    result.message);
                return new BridgeResult(200, result);
            }
            catch (Exception ex)
            {
                Main.Mod?.Logger.Error($"关卡 {request.levelId} 打开失败：{ex}");
                PublishProgress(requestId, request.levelId, "error", 0L, -1L, "谱面打开失败。");
                return BridgeResult.Error("OPEN_FAILED", "谱面打开失败，请查看游戏日志。", requestId);
            }
            finally
            {
                if (!busyHandedOff)
                {
                    Volatile.Write(ref _busy, 0);
                }
            }
        }

        public static void WriteJson(HttpListenerResponse response, int statusCode, string json, string? origin)
        {
            var buffer = Encoding.UTF8.GetBytes(json);
            response.StatusCode = statusCode;
            response.ContentType = "application/json; charset=utf-8";
            response.ContentEncoding = Encoding.UTF8;
            ApplyCors(response, origin);
            response.ContentLength64 = buffer.Length;
            response.OutputStream.Write(buffer, 0, buffer.Length);
        }

        public static void WriteOptions(HttpListenerResponse response, string? origin)
        {
            response.StatusCode = 204;
            ApplyCors(response, origin);
            response.ContentLength64 = 0;
        }

        /// <summary>
        /// Opens <paramref name="path"/> in the editor, turning exceptions from the game's
        /// scene or editor code into an OPEN_FAILED response. Shared by the automatic
        /// path and the in-game picker. Must run on the Unity main thread.
        /// </summary>
        internal static BridgeResponse OpenLevelSafely(string path, int levelId)
        {
            try
            {
                return OpenLevel(path, levelId);
            }
            catch (Exception ex)
            {
                Main.Mod?.Logger.Error($"关卡 {levelId} 打开失败：{ex}");
                return BridgeResponse.Fail("OPEN_FAILED", "谱面打开失败，请查看游戏日志。");
            }
        }

        private static BridgeResponse OpenLevel(string path, int levelId)
        {
            if (ADOBase.isLevelEditor && ADOBase.editor != null)
            {
                ADOBase.editor.CheckUnsavedChanges(() => ADOBase.editor.OpenLevel(path));
                Main.Mod?.Logger.Log($"已请求在编辑器中打开关卡 {levelId}：{path}");
                return BridgeResponse.Ok("谱面已下载，正在等待游戏确认并打开。", "opening");
            }

            if (ADOBase.loader == null)
            {
                return BridgeResponse.Fail("GAME_NOT_READY", "游戏场景尚未准备好，请稍后重试。");
            }

            scnEditor.levelToOpenOnLoad = path;
            ADOBase.loader.LoadSceneWithTransition(WipeDirection.StartsFromRight, "scnEditor");
            Main.Mod?.Logger.Log($"已请求从当前场景切换到编辑器并打开关卡 {levelId}：{path}");
            return BridgeResponse.Ok("谱面已下载，正在切换到编辑器。", "opening");
        }

        private void PublishProgress(
            string requestId,
            int levelId,
            string state,
            long loaded,
            long total,
            string message)
        {
            var progress = new LevelProgressEvent
            {
                requestId = requestId,
                levelId = levelId,
                state = state,
                loaded = loaded,
                total = total,
                percentage = CalculatePercentage(loaded, total),
                message = message ?? string.Empty
            };
            _events.Publish("progress", requestId, BridgeJson.Serialize(progress));

            // "success" only means the scene switch was requested; the overlay
            // stays in Opening until it sees the level actually loaded.
            var phase = state == "downloading" ? OverlayPhase.Downloading
                : state == "selecting" ? OverlayPhase.Selecting
                : state == "opening" || state == "success" ? OverlayPhase.Opening
                : state == "error" ? OverlayPhase.Error
                : state == "cancelled" ? OverlayPhase.Hidden
                : OverlayPhase.Preparing;
            DownloadOverlayState.Update(requestId, s => s.With(
                phase: phase,
                loaded: loaded,
                total: total,
                message: message ?? string.Empty));
        }

        private static int CalculatePercentage(long loaded, long total)
        {
            if (total <= 0L)
            {
                return -1;
            }

            return (int)Math.Max(0L, Math.Min(100L, loaded * 100L / total));
        }

        internal static void ApplyCors(HttpListenerResponse response, string? origin)
        {
            if (!IsAllowedOrigin(origin))
            {
                return;
            }

            response.Headers["Access-Control-Allow-Origin"] = origin;
            response.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
            response.Headers["Access-Control-Allow-Headers"] = "Content-Type";
            response.Headers["Access-Control-Allow-Private-Network"] = "true";
            response.Headers["Access-Control-Max-Age"] = "86400";
        }

        internal static bool IsAllowedOrigin(string? origin)
        {
            if (string.IsNullOrWhiteSpace(origin))
            {
                return false;
            }

            var allowedOrigins = new[]
            {
                "https://adofaiaqr.cn",
                "https://www.adofaiaqr.cn",
                "http://localhost:3000",
                "http://127.0.0.1:3000",
                "https://localhost:3000",
                "https://127.0.0.1:3000"
            };

            foreach (var allowedOrigin in allowedOrigins)
            {
                if (origin.Equals(allowedOrigin, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
