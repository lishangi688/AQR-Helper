using System;
using System.Collections.Generic;
using System.Threading;
using AQRLiteHelper.Overlay;

namespace AQRLiteHelper.Bridge
{
    /// <summary>
    /// A download waiting for the player to pick which .adofai to open. It owns the
    /// bridge's busy flag until it finishes, so another request cannot replace the
    /// picker (it gets 409 BUSY instead). It finishes exactly once — chosen, failed
    /// or cancelled — and reports that single outcome to the website.
    /// </summary>
    internal sealed class LevelSelection
    {
        private readonly Action<string, string> _finish;
        private int _finished;

        /// <param name="finish">
        /// Receives the final progress state ("success", "error" or "cancelled") and
        /// message; publishes it and releases the busy flag.
        /// </param>
        public LevelSelection(string requestId, int levelId, IReadOnlyList<LevelCandidate> candidates, Action<string, string> finish)
        {
            RequestId = requestId;
            LevelId = levelId;
            Candidates = candidates;
            _finish = finish;
        }

        public string RequestId { get; }

        public int LevelId { get; }

        public IReadOnlyList<LevelCandidate> Candidates { get; }

        /// <summary>Opens <paramref name="candidate"/>. Main thread only.</summary>
        public BridgeResponse Choose(LevelCandidate candidate)
        {
            if (!TryFinish())
            {
                return BridgeResponse.Fail("SELECTION_CLOSED", "选择已结束。");
            }

            Main.Mod?.Logger.Log($"选择打开关卡 {LevelId} 的谱面：{candidate.RelativePath}");
            DownloadOverlayState.Update(RequestId, s => s.With(levelPath: candidate.Path));
            var result = BridgeHandlers.OpenLevelSafely(candidate.Path, LevelId);
            _finish(result.success ? "success" : "error", result.message);
            return result;
        }

        public void Cancel()
        {
            if (TryFinish())
            {
                Main.Mod?.Logger.Log($"已取消打开关卡 {LevelId}，文件保留在下载目录。");
                _finish("cancelled", "已取消打开谱面，文件保留在下载目录。");
            }
        }

        private bool TryFinish()
        {
            return Interlocked.Exchange(ref _finished, 1) == 0;
        }
    }
}
