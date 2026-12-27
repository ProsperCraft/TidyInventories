# Tidy Inventories and Auto Crafting

Sort all of your chests by theme, and autocraft from chests with + in handbook.

Everything happens on the player's side, so it also works on servers that do not have it. A server that has it gives it to every player who joins. Needs Vintage Story 1.22.8.

## Crafting from chests

Every 3×3 recipe in the handbook gets a **+** button, including handbook pages shown inside other mods' books.

- **Click +** to fill your crafting grid with one craft of the recipe shown.
- **Shift-click +** to fill as many crafts as your ingredients and stack sizes allow.
- **Take the result yourself** from the output slot. The mod fills the grid; it does not take the finished item.

The recipe you clicked always comes first. If what you carry covers it, no chests are opened. Otherwise the mod opens the chests in reach and uses carried items first, then chests. Only if that recipe cannot be completed does it try other recipes for the same item with the same layout, such as one that takes a copper chisel instead of a bronze one. If nothing can be completed, it fills in what it has and tells you what is missing.

Items already in the grid that the recipe can use stay there. Anything else goes back to your bags, or to a chest if your bags are full. If there is no room, nothing moves. Before a complete fill, the game's own recipe check must accept the layout.

Keep the inventory window open while the grid fills. Closing it makes the game return the items to your bags.

## Sorting

With an empty cursor, middle-click a slot:

- **Chest:** sorts every open chest together. Each kind of item goes to the chest that already holds the most of it, then each chest is ordered by kind and name.
- **Backpack:** puts your backpack items away in open chests within reach, or just sorts your bags if none are open.
- **Hotbar:** sorts the ten main slots.

### Sorting by theme

Type `.tidy nearby` to organize everything in reach at once:

1. It opens the chests in reach and merges part stacks across all of them.
2. Each chest gets one theme: stone and earth; metal, ore and machine parts; wood and fibre; leather, bone and creature parts; plants and seeds; food; tools and weapons; clothes, books and keepsakes; or light, furniture and decor.
3. Items of one kind are placed together, then by name, and your backpack items are put away too. Your hotbar is left alone.
4. The chat lists what is in each chest.

- A chest keeps the theme it already holds the most of, so doing it again moves little or nothing.
- With fewer chests than themes, related themes share a chest. A theme too big for one chest gets several. Spare chests are left empty.
- Food goes where it keeps longest, such as a storage vessel.
- Nothing is ever moved from a chest into your bags.

A big, completely full wall can take several minutes, and you need to stay close. `.tidy rate 250` makes it about three times as fast.

Supported storage includes chests, baskets and storage vessels. Machines, shops and tabbed storage are not touched. There is no limit on the number of chests; big sorts just take longer.

Escape, another middle-click or `.tidy stop` cancels. Other clicks and keys pause it briefly. Middle-click is left alone outside survival mode.

## Which chests it opens

By default the mod opens only chests you could right-click yourself: within normal reach, in view, and allowed by land claims. All of them open at once.

`.tidy walls on` also opens chests in reach that you cannot see, for example behind other chests. Reach and land claims still apply. **Some servers may not allow this, so check the rules first.** `.tidy walls off` turns it off again.

## Commands

| Command | What it does |
|---|---|
| `.tidy` | Help |
| `.tidy nearby` | Open the chests in reach, give each one a theme, put backpack items away |
| `.tidy status` | What it is doing now |
| `.tidy stop` | Cancel |
| `.tidy rate 1500` | Pause between sorting moves, 250–5000 ms (default 750) |
| `.tidy walls on` / `off` | Include chests you cannot see (default off) |

## Settings

`ModConfig/prospertidyinventories.json`. Restart the game after editing it.

| Setting | Default | Meaning |
|---|---|---|
| `IntervalMs` | 750 | Pause after each sorting move (250–5000) |
| `CraftIntervalMs` | 250 | Pause after each crafting move (100–5000) |
| `TimeoutMs` | 6000 | How long to wait for the server (4000–30000) |
| `OpenChestsBehindWalls` | false | Same as `.tidy walls` |
| `LogEveryMove` | false | Log each move, for troubleshooting |

## How it moves items

It sends the same move and swap requests the game sends, one at a time, and waits for the server to confirm each one. It never drops or creates items. If the server does not answer, the job stops. Sorting skips a move the server clearly refuses.

Stacks at different stages of spoilage stay separate. Avoid sorting chests while another player is using them.

## Building

Needs .NET 10, with `VINTAGE_STORY` set to the game's folder.

```sh
dotnet build TidyInventories.csproj -c Release
dotnet run --project tests/Tests.csproj -c Release
```

MIT License.
