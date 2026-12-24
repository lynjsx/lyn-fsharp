# Live pages

`live "channel" (load ())` is state that is loaded anew when the server says that the channel has news.

```fsharp
// ui/pages/index.lynfs
let private said = System.Collections.Concurrent.ConcurrentQueue<string>()

[<Rpc>]
[<Public>]
let lastWords (count: int) : string list = said |> Seq.toList |> List.rev |> List.truncate count |> List.rev

[<Rpc>]
[<Public>]
[<RateLimit(30, 60)>]
let say (text: string) : unit =
    let clean = text.Trim()
    if clean = "" || clean.Length > 200 then fail 422 "Say something short."
    said.Enqueue clean
    liveNotify "chat"

[<Page "/">]
let Chat () =
    let words = live "chat" (lastWords 20)
    let draft = state ""
    let send () =
        say draft
        draft <- ""
    <main>
        <ul>{for w in words -> <li>{w}</li>}</ul>
        <form onSubmit={fun _ -> send ()}>
            <input value={draft} onInput={fun e -> draft <- e.value} aria-label="Text" />
            <button>Say</button>
        </form>
    </main>
```

What stands behind the channel is a call of an `[<Rpc>]` function: the server runs it for the first drawing, and the
browser asks for it again after `liveNotify "chat"`. Its guards go for both.

The browser asks for news every few seconds, more often while there are any. One request is for all channels of a page.

Everybody may follow every channel until `app/AppSetup.fs` names the open ones: `Live.allow [ "chat"; "orders:*" ]`. What
`Live.send "chat" value` sends along can be read by who follows the channel, so don't put secrets there: the page gets its
data from the function, which has guards.
