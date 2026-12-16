# revit-write-mcp

Lets Claude make **reviewed, verified edits** to the model open in Revit. It's written for
accuracy first: every change is previewed, approved by a person in Revit, checked as it is
made, and recorded.

It's the write side of the HLN compliance pipeline. `compliance-check` finds the problems;
this applies the agreed fixes. Its batch format is a superset of compliance-check's
`revit-local/intents-schema.json` (v1).

> Status: v0.1. Everything builds and the protocol, validation and MCP layers are tested.
> **The Revit add-in hasn't been run inside Revit yet.** Test it on a copy of a model first
> (see "First test").

## How it works

```
Claude ⇄ MCP over stdio ⇄ revit-write-mcp.exe ⇄ 127.0.0.1 TCP (token-protected) ⇄ Revit add-in
                          (C#, validates)                                          (C#, runs on Revit's thread)
```

* **Add-in** (`src/RevitWrite.Addin`) starts with Revit. It listens on 127.0.0.1 only, on a
  port the OS picks, and accepts only requests carrying a random per-session token. It writes
  the port and token to `%LOCALAPPDATA%\RevitWriteMcp\sessions\<pid>.json`. Requests are
  queued and run on Revit's thread through an `ExternalEvent`, the only supported way to
  call Revit's API from outside.
* **MCP server** (`src/RevitWrite.McpServer`) is what Claude launches. It reads the session
  file, checks batches offline, and relays requests. It contains no Revit code.
* **Protocol** (`src/RevitWrite.Protocol`) holds what both sides share: length-prefixed JSON
  framing, the intent model, and the validator.

## The write path: read → preview → approve → apply

1. **Read exactly.** `revit_get_element` returns every parameter with its exact value,
   converted from Revit's internal units with `UnitUtils` (lengths in mm, areas in m², volumes
   in m³, angles in degrees), plus the display text as evidence. It doesn't use
   `AsValueString()` for numbers, because that rounds to the project's display settings.
2. **Preview.** `revit_preview_intents` runs the whole batch for real inside a
   `TransactionGroup`, checks every result, then **rolls everything back**. It returns
   before / requested / actual for each intent, any warnings Revit raised, every element a
   delete would take with it, and how many instances each type edit affects.
3. **Approve.** `revit_apply_intents(preview_id)` opens a dialog **in Revit** listing every
   change, with type edits, deletions and warnings called out. The default button is
   **Reject**. Nothing happens unless the person at the computer clicks Apply.
4. **Apply.** It applies exactly the previewed batch, and only if the model hasn't changed
   since the preview: any edit, undo or sync makes the preview stale. Every change is
   checked **before it's committed**, and anything that comes out differently is rolled
   back. It's checked again after commit, then compared with the preview. Atomic batches
   (the default) are all or nothing. Everything is **one undo step**, "Claude: \<job\>".
5. **Record.** A manifest of the batch, preview, decision, approver, result and model goes
   to `%LOCALAPPDATA%\RevitWriteMcp\manifests`, whether the batch was applied or rejected.

### What is refused rather than guessed

| Situation | What happens |
|---|---|
| The batch names a different model from the active one | Refused (title, file name, path or central name must match) |
| A numeric value without a unit, or a unit that doesn't fit (degrees for a length) | Refused |
| A parameter name that matches more than one parameter | Refused; the message lists them so you can use `parameter_guid` or `builtin` |
| The parameter is on the type but the intent says instance (or the reverse) | Refused, saying where it is. Type edits are never inferred. |
| `expect` doesn't match the current value | Refused: the model changed since it was read |
| `id` and `unique_id` point to different elements | Refused |
| The element is pinned | Refused unless `allow_pinned` |
| The element is checked out by someone else, or changed or deleted in central since your last sync | Refused |
| Read-only, family, linked or read-only-opened model | Refused |
| Revit is busy (a command or dialog is open) and doesn't pick the request up | Cancelled, so it can't run later |
| A typo'd field (`valu`) | Refused, naming the field |
| A level, material or type given by a name that matches more than one element, or none exactly (names are case-sensitive) | Refused; the message lists the candidates or near misses |
| A `value_element` that is the wrong kind of element (a wall where a material is needed) | Refused |
| A parameter that points at another element given a plain `value` (a number or name) | Refused; use `value_element` |
| `change_type` to a type the element can't take (not in `valid_types`) | Refused |
| `place_family` with a point that isn't on the host, or a `z` that disagrees with level + `offset_mm` | Rolled back / refused, so nothing lands somewhere other than asked |
| A family placement type other than level-based, two-level-based or hosted (face-based, line-based, work-plane) | Refused |

## Tools

| Tool | Changes the model? | |
|---|---|---|
| `revit_status` | no | Active model, open models, pending previews, latest manifests |
| `revit_find_elements` | no | Elements of a category (with family; levels with elevation), paginated |
| `revit_get_element` | no | Every parameter, exact values with units; types it can change to |
| `revit_validate_intents` | no | Offline check; no Revit needed |
| `revit_preview_intents` | **no** (rolled back) | Dry run; returns a `preview_id` |
| `revit_apply_intents` | yes, after approval in Revit | Applies a preview |

## Intents (v2)

See `schema/intents-v2.schema.json`, `examples/fire-doors.json` and
`examples/references-types-placement.json`. Actions: `set_parameter`, `move_element`,
`delete_element`, `rename_element`, `change_type`, `place_family`, `comment`. Each intent needs
a `reason`.

### Parameters that point at other elements

A level, material or phase parameter takes `value_element` instead of `value`:
`{"unique_id": ...}`, `{"id": ...}`, `{"name": ...}` or `{"none": true}` to clear it. A name is
looked up only when the kind of element is known: from the parameter (a material parameter, or a
builtin such as `SCHEDULE_LEVEL_PARAM` or `PHASE_CREATED`), or from `"kind": "level" | "material" |
"phase"`. The name must match exactly one element. The resolved element must be the right kind.
`expect_element` guards against the reference having changed since it was read. `get_element` reads these
parameters as `{id, unique_id, name, category}`, not a bare id.

### change_type

`"type": {"family": "Single-Flush", "name": "926 x 2040mm"}` (or `unique_id`) must be one of the
element's `valid_types`, which `get_element` lists. Use `expect_element` for the current type. The
change is checked against `GetTypeId()` before and after commit. Pinned elements need
`allow_pinned`.

### place_family

Creates a new instance, so it has no `target`.
* `type`: a loaded family type.
* `level`.
* `location_mm`: `[x, y]` in the project's internal coordinates, the same frame `get_element` reports locations in.
* `offset_mm`: height above the level.
* `rotation_deg`: rotation about the vertical.
* `host`: by `unique_id` or `id`. A door or window needs a wall, and its point must lie on the wall's location line. Hosted elements take no rotation or offset.
* `set`: instance parameters for the new element.

Supported placement types are level-based, two-level-based (columns) and hosted. Before and after
commit, the add-in checks the new element's type, level, position (to 0.01 mm, or 0.1 mm in plan
when hosted), host, rotation and every `set` value. If any of them is not as asked, the
placement is rolled back. The new element's ids are returned in `created`. Those from a preview are
discarded with the rollback; apply returns the real ones.

Changes from compliance-check's v1:
* **`document` is required**, so a batch can't land on the wrong model.
* `set_parameter` can select by `parameter_guid` or `builtin` as well as name, and takes
  `scope` (`instance` by default, or `type`).
* Numbers take a `unit` (`value_mm` still works). v1 treated a bare number as Revit internal
  feet; v2 refuses that and requires `"unit": "internal"` if you really mean it.
* `expect` / `expect_unit` guard against overwriting a value that has changed.
* `atomic` (default true) and `allow_pinned`.

## Install (Windows)

Needs the .NET 8 SDK (10 for Revit 2027) and Revit 2025, 2026 or 2027.

```powershell
git clone https://github.com/mgc2375/revit-write-mcp
cd revit-write-mcp
./scripts/deploy.ps1 -RevitVersion 2026     # close Revit first
```

This installs the add-in into `%APPDATA%\Autodesk\Revit\Addins\2026\` and publishes a
self-contained `dist\server\revit-write-mcp.exe`. It then prints the command to register
the exe:

```powershell
claude mcp add revit-write -- "C:\path\to\revit-write-mcp\dist\server\revit-write-mcp.exe"
```

Start Revit and allow the add-in when Revit asks. `revit_status` should then show your model.

If several Revits are open, the server uses the most recently started one; set
`REVIT_WRITE_PID` to choose. Logs are in `%LOCALAPPDATA%\RevitWriteMcp\logs\addin.log`.

## First test (do this on a copy)

1. Open a **detached copy** of a real model.
2. Ask Claude to read a door with `revit_get_element`, and check the values against Revit's
   Properties panel.
3. Preview one text change, e.g. set `Comments` with `expect`. Check that the model is unchanged
   afterwards (preview rolls back).
4. Apply it. Check the dialog, that Ctrl+Z undoes it in one step, and that the manifest exists.
5. Try the refusals: wrong `document`, a stale preview (edit something by hand between
   preview and apply), a pinned element, a length without a unit.

## Build and test (any OS)

```bash
dotnet build RevitWriteMcp.sln -c Release      # add-in builds against reference-only Revit API packages
dotnet test tests/RevitWrite.Tests
```

## Not yet

* Face-based, line-based and work-plane-based families; placing several copies from one intent.
* Referring, within one batch, to an element placed earlier in that batch.
* Joins, sheets and views; system families (walls, floors) are not placed.
* Revert batches built from a manifest (Revit's undo covers a single session).
* Running inside Revit in CI: needs a Windows machine with Revit.
