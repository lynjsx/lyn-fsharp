# Ready-made components

```sh
lynfs ui:list
lynfs ui:add DataTable      # copies ui/components/DataTable.lynfs into the app
```

The copy is yours: change it as you like. Lyn doesn't touch it again.

```fsharp
// ui/pages/index.lynfs
[<Page "/">]
let Teas () =
    let teas = [ for i in 1 .. 100 -> [ $"Tea {i}"; string (i % 9 + 3) ] ]
    let page = state 1
    let turn n = page <- n
    <main>
        <DataTable columns={[ "Name"; "Price" ]} rows={teas} perPage={10} title="Teas" />
        <VirtualList items={teas |> List.map List.head} height={200} />
        <CrudPanel initial={[ "Balcony"; "Front row" ]} title="Seats" />
        <Pagination total={120} perPage={10} onPage={turn} />
        <p id="page">Page {page}</p>
    </main>
```

| | |
| --- | --- |
| `DataTable` | A table with a search, sorting, rows to pick and pages |
| `VirtualList` | A list of thousands of rows of which only the visible ones are in the page |
| `CrudPanel` | Adds, changes and deletes names in the browser. For prototypes: nothing is kept |
| `Pagination` | A bar of pages that tells its handler which one was chosen |

## A page for a table

```sh
lynfs make:crud Book --fields=title:string,price:float,notes:text --auth
```

This writes `ui/pages/books.lynfs`, which lists, searches, sorts, adds, changes and deletes the rows of the table `books`,
and a migration when there is no such table yet. For a table that exists, leave `--fields` out. Columns that look like
secrets or rights are left out then.

With `--auth` only signed-in visitors get in. Without it everybody can change the rows.

`lynfs ui:export FILE` makes one `.lyn-ui.json` file of a component, and `lynfs ui:install FILE` puts it into another app.
Read what others made before you install it: it is code that runs on your server.
