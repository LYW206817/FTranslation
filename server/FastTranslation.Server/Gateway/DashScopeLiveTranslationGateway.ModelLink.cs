using System.Net.WebSockets;
using System.Text.Json;

namespace FastTranslation.Server.Gateway;

internal sealed partial class DashScopeLiveTranslationGateway
{
    // 旧连接收尾时仍可能出现迟到的开口事件。独立编号区防止相同 item_id 串到新视频。
    internal sealed class ModelLink(WebSocket socket, byte[] output, CancellationToken lifetime, int offset,
        LiveTranslationUsage.Segment meter) : IAsyncDisposable
    {
        private const int IdRange = 65_536;
        private readonly CancellationTokenSource _lifetime = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        private Task<Frame>? _read;
        private Task<bool>? _finish;

        internal WebSocket Socket { get; } = socket;
        internal LiveCaptionAssembler Captions { get; } = new();
        internal LiveSpeechFocus Focus { get; } = new();
        internal LiveAudioBreak Breaks { get; } = new();
        internal LiveTranslationUsage.Segment Meter { get; } = meter;
        internal bool IsReplacement => offset != 0;
        internal int Offset => offset;
        private int? _firstVisibleId;

        internal bool StartsReplacement(LiveCaption line)
        {
            if (!IsReplacement) return false;
            // 空发言也会占编号。首个有正文的发言在单侧增量期间持续标记，不能让双语或下一片继承。
            if (line.HasTextProgress) _firstVisibleId ??= line.Id;
            return line.Id == _firstVisibleId && line.SourceStart == 0 && line.TargetStart == 0 &&
                (string.IsNullOrWhiteSpace(line.Text) || string.IsNullOrWhiteSpace(line.Target));
        }
        internal bool HasFailed { get; set; }
        internal int NextOffset => offset + IdRange;
        private Task<Frame> Pending => _read ??= ReceiveAsync(Socket, output, _lifetime.Token);
        internal Task Read => Pending;

        internal int ClientId(int local)
        {
            if (local is <= 0 or > IdRange || local > int.MaxValue - offset)
                throw new InvalidDataException("Invalid live caption identifier.");
            return offset + local;
        }

        internal async Task<JsonElement> TakeAsync()
        {
            var task = Pending;
            _read = null;
            return (await task.ConfigureAwait(false)).Json();
        }

        internal void Finish()
        {
            _lifetime.CancelAfter(FinishTimeout);
            // 结束写入和已有读取互不覆盖。即使写入失败，已读到的字幕和回执也必须交付。
            _finish = SendFinishAsync();
        }

        private async Task<bool> SendFinishAsync()
        {
            try
            {
                await SendAsync(Socket, new { type = "session.finish" }, _lifetime.Token).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (IsTransportFault(ex))
            {
                await _lifetime.CancelAsync().ConfigureAwait(false);
                return false;
            }
        }

        internal async Task ConfirmAsync()
        {
            if (_finish is null || !await _finish.ConfigureAwait(false))
                throw new InvalidDataException("Session ended before finish.");
            Meter.IsConfirmed = true;
        }

        // 另一侧异常中断时，先停止本链的在途读取，结算已抵达的用量，不再向桌面发送字幕。
        internal async Task<int?> SettlePendingAsync(LiveTranslationUsage usage)
        {
            if (_read is null) return null;
            await _lifetime.CancelAsync().ConfigureAwait(false);
            try
            {
                var frame = await TakeAsync().ConfigureAwait(false);
                var type = frame.String("type");
                if (type == "session.finished") await ConfirmAsync().ConfigureAwait(false);
                if (type == "response.done") return usage.Observe(Meter, frame.Field("response").Field("usage"));
            }
            catch (Exception ex) when (IsTransportFault(ex))
            {
                // 无完整回执仍按已送音频的异常结算规则处理。
            }
            return null;
        }

        public async ValueTask DisposeAsync()
        {
            await _lifetime.CancelAsync().ConfigureAwait(false);
            Socket.Dispose();
            await ObserveReadAsync(_read).ConfigureAwait(false);
            if (_finish is not null) await _finish.ConfigureAwait(false);
            _lifetime.Dispose();
        }
    }
}
