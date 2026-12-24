# Editors

`lynfs lsp` is a language server. It speaks the Language Server Protocol over its input and output, and works with every
editor that does. It has

- errors while you type, the ones of `lynfs check`, in the files that aren't open too,
- completion: tags, parameters, attributes, names, and what a value has behind a dot,
- types on hover, and going to a definition, also in `app/` and across `.lynfs` and `.lfs`,
- the outline of a file.

F#'s own compiler checks the whole project each time, which takes about a second for a small app. While a line isn't
finished, completion asks it about the rest of the file.

For Neovim 0.11 or newer:

```lua
vim.filetype.add({ extension = { lynfs = 'lynfs', lfs = 'lynfs' } })
vim.lsp.config('lynfs', { cmd = { 'lynfs', 'lsp' }, filetypes = { 'lynfs' }, root_markers = { 'lyn.json' } })
vim.lsp.enable('lynfs')
```

This has been tried with the protocol, not yet with an editor. There is no VS Code extension for `.lynfs` files yet, and
no formatter.
