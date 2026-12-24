# Security

Lyn F# is new and nobody has reviewed it for security. Its server part comes from Lyn C#, which went through several
rounds of hardening. How to report a problem is in [SECURITY.md](../SECURITY.md).

## What Lyn does

- Text in markup and attributes is escaped. Addresses such as `javascript:` in `href` and `src` are taken out. HTML
  comes in through `rawHtml` and `Page.head` only.
- Every endpoint and every `[<Rpc>]` function has to say who may use it. A server function without `[<Rpc>]` can't be
  called from outside, and one that no browser code uses has no address.
- Values reach the page only when browser code reads them. What a condition of the server ruled out doesn't, also in
  `if admin && opened`. Of a record only the fields that are read are sent.
- Calls from other sites are refused.
- Sessions are signed. In production the app doesn't start without an `APP_KEY`.
- Details of errors go to the log, and to pages only on your own computer.
- Studio exists only while developing and answers this computer only.
- The limits for bodies, headers and connections are set, and files in `public/` can't be left by `..` or links.

## What an app has to do itself

- **Check every id.** `[<Auth>]` says that somebody is signed in, not that the task with this id is theirs. Look it up:
  `WHERE id = ? AND user_id = ?`.
- Check again on the server what the page allows: a disabled button or a hidden form stops nobody.
- Put values behind SQL, never into it.
- `[<Shared>]` functions and everything that a handler reads can be read by everybody. Put no secret there.
- The state of a page is in the page. A total or a role that comes back from the browser may be anything.
- Limit what costs something: `[<RateLimit>]` on signing in, mails and uploads.
- Never pass on what a visitor wrote to `rawHtml` or `Page.head`.
- Run it behind a proxy that does HTTPS, and set `"hsts": true` in `lyn.json` then.
- Make an `APP_KEY` for each place where the app runs, and keep it out of Git.
