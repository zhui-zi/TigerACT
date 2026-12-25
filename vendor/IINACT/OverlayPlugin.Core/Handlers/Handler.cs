#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace RainbowMage.OverlayPlugin.Handlers;

internal abstract class Handler : IHandler, IEventReceiver
{
    public string Name { get; }
    protected ILogger Logger { get; }
    private EventDispatcher Dispatcher { get; }

    protected Handler(string name, ILogger logger, EventDispatcher eventDispatcher)
    {
        Name = name;
        Logger = logger;
        Dispatcher = eventDispatcher;
    }

    protected abstract void Send(JObject data);
    public void HandleEvent(JObject e) => Send(e);

    // False only for a WebSocket client on another machine; IPC subscribers are other
    // plugins in this game process.
    protected virtual bool IsLocalCaller => true;
    private bool refusalLogged;

    public void DataReceived(JObject data)
    {
        if (!data.ContainsKey("call")) return;

        var msgType = data["call"]?.ToString();
        switch (msgType)
        {
            case "subscribe":
                try
                {
                    foreach (var item in data["events"]?.ToList() ?? new List<JToken>())
                        Dispatcher.Subscribe(item.ToString(), this);
                }
                catch (Exception ex)
                {
                    Logger.Log(LogLevel.Error, Resources.WSNewSubFail, ex);
                }

                return;
            case "unsubscribe":
                try
                {
                    foreach (var item in data["events"]?.ToList() ?? new List<JToken>())
                        Dispatcher.Unsubscribe(item.ToString(), this);
                }
                catch (Exception ex)
                {
                    Logger.Log(LogLevel.Error, Resources.WSUnsubFail, ex);
                }

                return;
            default:
                Task.Run(() =>
                {
                    try
                    {
                        var response = Dispatcher.CallHandlerFrom(data, IsLocalCaller);

                        if (response != null && response.Type != JTokenType.Object)
                            throw new Exception("Handler response must be an object or null");

                        if (response == null)
                        {
                            response = new JObject();
                            response["$isNull"] = true;
                        }

                        if (data.ContainsKey("rseq")) response["rseq"] = data["rseq"];

                        var jObject = response.ToObject<JObject>()!;
                        
                        Send(jObject);
                    }
                    catch (UnauthorizedAccessException ex)
                    {
                        // Answer rather than stay silent, so the page's promise settles and
                        // says why. Logged once per connection: a device that keeps trying
                        // must not be able to flood the log.
                        if (!refusalLogged)
                        {
                            refusalLogged = true;
                            Logger.Log(LogLevel.Warning, "{0}: refused a call from another device. {1}", Name, ex.Message);
                        }

                        Send(Refusal(data, ex.Message));
                    }
                    catch (Exception ex)
                    {
                        Logger.Log(LogLevel.Error, Resources.WSHandlerException, ex);
                    }
                });
                break;
        }
    }

    // The same shape handlers use to report their own failures: "$error", with the request's
    // sequence number so the caller can match the reply to its promise.
    internal static JObject Refusal(JObject request, string reason)
    {
        var refusal = new JObject { ["$error"] = reason };
        if (request.ContainsKey("rseq")) refusal["rseq"] = request["rseq"];
        return refusal;
    }

    public virtual void Dispose() => Dispatcher.UnsubscribeAll(this);
}
