# Tests

`lynfs check` compiles everything and ends with 1 when something is wrong: run it in CI.

What Lyn itself does for its tests works for an app too: start it, ask for pages and call server functions.

```sh
lynfs serve my-app --port=8123 &
curl -i http://127.0.0.1:8123/
curl http://127.0.0.1:8123/_lyn/rpc -H 'X-Lyn-Rpc: 1' -H 'Content-Type: application/json' -d '{"fn": "orderTickets", "args": [3]}'
```

For what happens in the browser, open the pages in jsdom or a browser with the tool you know. `tests/lib.mjs` in this
repository does it with jsdom.

Code in `app/` is ordinary F#. Keep what is worth testing by itself there, and use any test library for it. There is
no test helper of Lyn's own yet.
