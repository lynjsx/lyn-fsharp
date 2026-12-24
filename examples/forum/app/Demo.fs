/// Who may sign in how. The word that is in this file is only good while developing.
module Demo

open Lyn

let developing = not (Setup.production ())

let private given = System.Environment.GetEnvironmentVariable "DEMO_PASSWORD" |> Option.ofObj |> Option.defaultValue ""

/// DEMO_LOGIN=on makes a public demo: the sign-in page shows the accounts, and a press takes one.
let isOpen = developing || (System.Environment.GetEnvironmentVariable "DEMO_LOGIN" = "on" && given <> "")

/// The password of the seeded accounts; without one nobody can sign in to them.
let password = if developing then "demo1234" else given
