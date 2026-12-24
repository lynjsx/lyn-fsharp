namespace Lyn

open System
open System.Collections.Generic
open System.IO
open LynServer.Admin
open LynServer.Auth
open LynServer.Http
open LynServer.Runtime

/// A file that somebody sends, as the parameter of an endpoint: `let import (file: Upload) = file.TextContent()`.
type Upload = LynServer.Http.UploadedFile

/// Slow results, kept for a while.
module Cache =
    /// The value that is kept under this name, or what `work` returns, which is kept for so many seconds then.
    let remember (key: string) (seconds: int) (work: unit -> 'T) : 'T =
        Values.read<'T> (LynServer.Cache.LynCache.Remember(key, Nullable seconds, Func<obj>(fun () -> Values.wire null (box (work ())))))
    let get<'T> (key: string) : 'T option = LynServer.Cache.LynCache.Get key |> Option.ofObj |> Option.map Values.read<'T>
    let put (key: string) (seconds: int) (value: 'T) : unit = LynServer.Cache.LynCache.Put(key, Values.wire null (box value), Nullable seconds) |> ignore
    let forget (key: string) : unit = LynServer.Cache.LynCache.Forget key
    let clear () : unit = LynServer.Cache.LynCache.Flush()

/// Mail, by the server that `Setup.smtp` names in app/AppSetup.fs. Without one it isn't sent, only kept: while developing,
/// Studio shows it.
module Mail =
    /// `Mail.send "ann@example.com" "Welcome" (<p>Hello</p>)`
    let send (address: string) (subject: string) (body: LynNode) : unit = LynServer.Mail.LynMail.Send(address, subject, body.Html, null, null)
    /// Without markup.
    let sendText (address: string) (subject: string) (text: string) : unit = LynServer.Mail.LynMail.Send(address, subject, null, text, null)
    /// The same, by the queue.
    let queue (address: string) (subject: string) (body: LynNode) : string =
        LynServer.Queue.LynQueue.KeepInFolder()
        LynServer.Mail.LynMail.Queue(address, subject, body.Html, null, null)

/// Files of the app in storage/files. A key is a path below it: "invoices/2026/7.pdf".
module Files =
    let private disk () =
        LynServer.Storage.LynStorage.LocalDisk(Path.Combine(Path.GetDirectoryName(string LynServer.Queue.LynQueue.AppFolder), "files")) :> LynServer.Storage.LynStorage.IDisk
    let save (key: string) (content: byte[]) : unit = disk().Put(key, content) |> ignore
    let read (key: string) : byte[] option = disk().Get key |> Option.ofObj
    let exists (key: string) : bool = disk().Exists key
    let delete (key: string) : unit = disk().Delete key |> ignore

/// What the pages with live follow.
module Live =
    /// Only these channels may be followed; "orders:*" stands for all that begin so.
    let allow (channels: string list) : unit = LiveHub.Global.Allow(Array.ofList channels) |> ignore
    /// Tells a channel something with a value in it, for programs that listen. `liveNotify` is enough for pages.
    let send (channel: string) (payload: 'T) : unit = LiveHub.Global.Notify(channel, Values.wire null (box payload)) |> ignore

/// Who is signed in, for programs that send a token instead of a cookie.
module Token =
    /// A token for this user, valid for so many hours: the program sends it as Authorization: Bearer ...
    let issue (user: Row) (hours: int) : string = LynAuth.IssueToken(LynAuth.StripPassword user.values, int64 hours * 3600L)
    let revoke (token: string) : unit = LynAuth.RevokeToken token

/// More that app/AppSetup.fs may say.
[<AutoOpen>]
module MoreSetup =
    module Setup =
        /// Reads who is signed in from an Authorization: Bearer token made with Token.issue.
        let tokens (app: LynApp) : unit = app.Use(LynApp.BearerTokenMiddleware()) |> ignore
        /// Lets pages of these other sites ask the endpoints.
        let cors (origins: string list) (app: LynApp) : unit = app.Use(CorsMiddleware(Array.ofList origins)) |> ignore
        /// Headers that tell browsers to be strict: no frames, no guessing of types.
        let safeHeaders (app: LynApp) : unit = app.Use(SecurityHeadersMiddleware()) |> ignore
        /// Runs around every request: it calls next, or answers itself.
        let around (work: LynRequest -> (LynRequest -> LynResponse) -> LynResponse) (app: LynApp) : unit =
            app.Use(LynMiddleware(fun request next -> work request next.Invoke)) |> ignore
        /// The Admin Console with settings of its own: `Setup.adminWith (fun admin -> admin.Title <- "Acme") app`
        let adminWith (change: AdminPanel.Config -> unit) (app: LynApp) : unit =
            let config = AdminPanel.Config()
            change config
            app.Admin config |> ignore
        /// The server that sends mail, and the sender's address. On port 465 the connection is encrypted from the start, on
        /// others from the greeting on: `Setup.smtp "smtp.example.com" 587 "shop@example.com" "user" password`
        let smtp (host: string) (port: int) (sender: string) (user: string) (password: string) : unit =
            let driver = LynServer.Mail.LynMail.SmtpDriver(host, port, sender[sender.IndexOf '@' + 1 ..])
            LynServer.Mail.LynMail.Use((if port = 465 then driver.ImplicitTls() else driver.StartTls()).Auth(user, password))
            LynServer.Mail.LynMail.DefaultFrom sender
        /// Mail goes to the terminal instead of to people.
        let mailToTerminal () : unit = LynServer.Mail.LynMail.Use(LynServer.Mail.LynMail.LogDriver())
        /// A tab of the Admin Console: its icon, its place and what it says below its name.
        let adminTab (name: string) (icon: string) (order: int) (about: string) : unit = LynServer.AdminGroups.Group(name, icon, order, about)
        /// Where a service of the app runs, when that isn't here.
        let service (name: string) (address: string) (secret: string) : unit = LynServer.Service.LynService.RegisterService(name, address, secret)
