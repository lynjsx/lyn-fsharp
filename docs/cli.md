# Commands and settings

`lynfs help` lists all commands. A folder can stand behind each; without one it is the current folder.

| | |
| --- | --- |
| `lynfs new my-app` | A new app: also `--minimal`, `--api`, `--saas`, and `--ext=lfs` for files that end in `.lfs` |
| `lynfs dev` | Serves the app with Studio, compiles what you change and shows it. `--port=8080`; with `--host=0.0.0.0` other computers can reach it |
| `lynfs serve --prod` | As in production: no Studio, no details in errors |
| `lynfs check` | Compiles everything and says what is wrong. `--format=json` or `github` for other programs |
| `lynfs build` | Makes a folder that runs without the compiler and your sources |
| `lynfs list` | Pages, endpoints and server functions, and who may use each. `--json` |
| `lynfs compile FILE` | The F# that a file becomes, with `--js` the JavaScript |
| `lynfs make:page about` | A file to start from: also `make:component`, `make:crud`, `make:model`, `make:migration`, `make:job` |
| `lynfs migrate` | Runs new migrations; `lynfs migrate:rollback`, `lynfs migrate:status` |
| `lynfs queue:work` | Works the jobs in a process of its own |
| `lynfs schedule:work` | Runs what is due, every minute; `lynfs schedule:run` does it once |
| `lynfs ui:add DataTable` | See [Ready-made components](ui-components.md) |
| `lynfs clear` | Empties the cache folder |
| `lynfs lsp` | See [Editors](editors.md) |

`.lynfs` and `.lfs` are the same language, and one project may have both. A mistake is shown as `ui/pages/index.lynfs:12:9`,
with what is wrong and often with what to write instead.

While you develop, the browser's code comes with source maps: the tools of a browser at the same computer show your `.lynfs`
files with the functions that run there, and a breakpoint goes to their lines. Nobody else gets them, and `--prod` and
`lynfs build` have none.

Libraries for the app go as `.dll` files into its folder `lib/`. There is no `.fsproj` and no NuGet in Lyn F# itself.

## lyn.json

| Key | What it is |
| --- | --- |
| `name` | The app's name |
| `navigation` | `spa` or `mpa`: see [Pages](pages.md#moving-between-pages) |
| `database` | The SQLite file |
| `login_path` | Where a page sends visitors who must sign in |
| `port` | 8080 |
| `hsts` | `true` behind a proxy with HTTPS: browsers use only HTTPS then |
| `trusted_proxies` | Addresses of proxies whose `X-Forwarded-For` counts |
| `sources`, `pages`, `components`, `public`, `cache`, `bootstrap`, `migrations` | Folders and files, when they have other names |

## .env

Lines with `NAME=value`, for this computer only. `env "NAME"` reads them, and what the system sets wins. Lyn itself
reads `APP_ENV` (`local` or `production`; a word that it doesn't know counts as production) and `APP_KEY`, the secret that
signs sessions and links.

## On a server

```sh
lynfs check my-app
lynfs build my-app --out=../my-app-built
```

The new folder has the app, `lyn.json` and the public files. Neither F#'s compiler nor your sources are in it, and it needs
only the .NET 11 runtime, and `sqlite3` for a database. How to start it is in the text that `lynfs build` prints. Set `APP_ENV=production` and
`APP_KEY` there.

Put a proxy in front that does HTTPS, such as Caddy or nginx.
