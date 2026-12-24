# Pages

A file in `ui/pages` is a page. Its place is its address:

| File | Address |
| --- | --- |
| `index.lynfs` | `/` |
| `about.lynfs` | `/about` |
| `products/index.lynfs` | `/products` |
| `products/[sku].lynfs` | `/products/mug`: the parameter `sku` |
| `docs/[...path].lynfs` | `/docs/a/b/c`: the parameter `path` is `a/b/c` |
| `layout.lynfs` | None: it is around the pages of its folder and the folders below |
| `not_found.lynfs` | None: it is shown for addresses that don't exist |

The last component of the file is the page. A component with `[<Page "/some/{id}">]` says its address itself, wherever its
file is.

```fsharp
// ui/pages/layout.lynfs
let Layout (children: LynNode) =
    Page.title "Tea shop"
    Page.head "<link rel=\"stylesheet\" href=\"/site.css\">"
    <div>
        <nav><a href="/">Home</a> <a href="/products">Products</a></nav>
        <main>{children}</main>
    </div>
```

```fsharp
// ui/pages/index.lynfs
let Home () = <h1>Welcome</h1>
```

```fsharp
// ui/pages/products/index.lynfs
module Products

type Product = { sku: string; name: string }

let products = [ { sku = "green-tea"; name = "Green tea" }; { sku = "mug"; name = "Mug" } ]

let ProductList () =
    let q = (Page.query "q").Trim()
    let found = products |> List.filter (fun p -> p.name.ToLowerInvariant().Contains(q.ToLowerInvariant()))
    Page.title "Products"
    <section>
        <form><input name="q" value={q} aria-label="Search" /></form>
        <ul>{for p in found -> <li><a href={$"/products/{p.sku}"}>{p.name}</a></li>}</ul>
    </section>
```

```fsharp
// ui/pages/products/[sku].lynfs
let ProductPage (sku: string) =
    if sku = "tea" then Page.redirect "/products/green-tea"
    else
        match Products.products |> List.tryFind (fun p -> p.sku = sku) with
        | None -> fail 404 $"There is no product {sku}."
        | Some product ->
            Page.title product.name
            <article><h1>{product.name}</h1></article>
```

```fsharp
// ui/pages/not_found.lynfs
let NotFound () = <p>Nothing here. <a href="/">Home</a></p>
```

## The page itself

`Page` has what belongs to the whole answer: `Page.title`, `Page.head`, `Page.meta`, `Page.status`, `Page.header`,
`Page.redirect`, `Page.redirectExternal`, `Page.notFound`, `Page.query` and `Page.path`. The page's title wins over the
layout's.

`Page.redirect` goes to this site only. `Page.redirectExternal` says that another site is meant.

`Page.head` puts HTML into the head as it is: never with something that a visitor wrote.

## Moving between pages

With `"navigation": "spa"` in `lyn.json` a click on a link loads only the page inside the layout; the layout keeps its
state. With `"mpa"` every page is loaded as a whole. `data-reload="true"` on a link asks for a whole page, as for a
download. In a handler it is `Browser.navigate "/products"`, and after signing in or out `Browser.visit "/"`, as the
layout changes too.
