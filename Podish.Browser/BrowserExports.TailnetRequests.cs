using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;

namespace Podish.Browser;

public static partial class BrowserExports
{
    // Two 2 MiB byte rings with four-word headers, plus two transport status words.
    private const int TailnetTransportSize = 2 * (2 * 1024 * 1024 + 4 * sizeof(int)) + 2 * sizeof(int);

    // The guest scheduler services these requests through the input ring.
    // It can be parked in Atomics.wait, where worker messages cannot run.
    private static void DispatchTailnetRequest(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < sizeof(int)) return;
        int id = BinaryPrimitives.ReadInt32LittleEndian(payload);
        try
        {
            using var request = JsonDocument.Parse(payload[sizeof(int)..].ToArray());
            var method = request.RootElement[0].GetString();
            var args = request.RootElement[1];
            switch (method)
            {
                case "GetTailnetControlStorage":
                    BrowserSabInterop.PublishTailnetStorage(id, false, AllocateHostTransport(1, TailnetTransportSize), TailnetTransportSize);
                    break;
                case "GetTailnetDerpStorage":
                    BrowserSabInterop.PublishTailnetStorage(id, true, AllocateHostTransport(2, TailnetTransportSize), TailnetTransportSize);
                    break;
                case nameof(StartControlSession):
                    Reply(StartControlSession(Arg(0), Arg(1), Arg(2), Arg(3), Arg(4)));
                    break;
                case nameof(PollControlSession):
                    ReplyNumber(PollControlSession(0));
                    break;
                case nameof(CopyControlNetmap):
                    Reply(CopyControlNetmap());
                    break;
                case nameof(CopyControlError):
                    Reply(CopyControlError());
                    break;
                case nameof(CopyControlAuthUrl):
                    Reply(CopyControlAuthUrl());
                    break;
                case nameof(ContinueControlAuthorization):
                    ReplyBool(ContinueControlAuthorization());
                    break;
                case nameof(StopControlSession):
                    if (_tailnetLive) StopTailnetDataPlane();
                    ReplyNumber(StopControlSession());
                    break;
                case nameof(PrepareLiveTailnetDataPlane):
                    ReplyBool(PrepareLiveTailnetDataPlane(args[0].GetInt32(), Arg(1)));
                    break;
                case nameof(PollTailnetRelay):
                    Reply(PollTailnetRelay(0));
                    break;
                case nameof(StopTailnetDataPlane):
                    StopTailnetDataPlane();
                    Reply("null", json: true);
                    break;
                default:
                    BrowserSabInterop.PublishTailnetResponse(id, false, "Unknown Tailnet request", false);
                    break;
            }

            string Arg(int index) => args[index].GetString() ?? "";
        }
        catch (Exception)
        {
            BrowserSabInterop.PublishTailnetResponse(id, false, "Tailnet request failed", false);
        }
        return;

        void Reply(string value, bool json = false) => BrowserSabInterop.PublishTailnetResponse(id, true, value, json);
        void ReplyNumber(int value) => Reply(value.ToString(CultureInfo.InvariantCulture), json: true);
        void ReplyBool(bool value) => Reply(value ? "true" : "false", json: true);
    }
}
