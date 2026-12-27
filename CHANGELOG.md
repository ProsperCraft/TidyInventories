# Changelog

## 0.6.0

- `.tidy nearby` now organizes all chests in reach together: part stacks are merged everywhere, and each chest gets one theme, such as tools, stone or wood.
- The chat lists what is in each chest when it is done, and says beforehand about how long a big sort takes.
- Food goes to the container where it keeps longest.
- Chests are ordered by kind first, then by name, so all axes or all planks sit together.
- `.tidy rate` can go down to 250 ms.
- Needs Vintage Story 1.22.8, which has an important security fix. 1.22.7 is no longer supported.

## 0.5.1

- First public version.
- Can be put on a server, which then gives it to every player who joins.

## 0.5.0

- New name: Tidy Inventories and Auto Crafting.
- **+** now tries the recipe you clicked first, using your bags and nearby chests, before any alternate ingredients.
- Only opens chests you can see by default. `.tidy walls on` includes the others in reach.
- Large sorts no longer stop after 1,024 moves.
- Middle-click is left alone outside survival mode.
- If the game's recipe check fails with an error, the grid is no longer filled anyway.
- A dedicated tree-seed chest is recognized by the item's real stack size.
- Much quieter log; `LogEveryMove` brings the details back.

## 0.4.5 and earlier

Private versions.
