# Key bindings

`/hotkeys` shows the current ones. Change them in `~/.tausharp/agent/keybindings.json`, then run `/reload`:

```json
{
  "app.model.select": "ctrl+m",
  "app.session.new": ["ctrl+n", "f2"],
  "app.suspend": []
}
```

An entry replaces the default keys; an empty list turns the action off. Keys are written as `ctrl+`, `shift+`, `alt+` and `super+` before a letter, digit, symbol or one of `enter`, `escape`, `tab`, `space`, `backspace`, `delete`, `insert`, `home`, `end`, `pageUp`, `pageDown`, `up`, `down`, `left`, `right`, `f1` to `f12`. The same key can be used for several actions that are not active at the same time.

Some terminals do not send every combination. `shift+enter` needs the Kitty keyboard protocol or a setting in the terminal; `ctrl+j` always makes a new line.

## Application

| Id | Keys | On Windows | Action |
|---|---|---|---|
| `app.interrupt` | `escape` |  | Cancel or abort |
| `app.clear` | `ctrl+c` |  | Clear the editor; twice exits |
| `app.exit` | `ctrl+d` |  | Exit when the editor is empty |
| `app.suspend` | `ctrl+z` | none | Suspend to background |
| `app.editor.external` | `ctrl+g` |  | Open external editor |
| `app.clipboard.pasteImage` | `ctrl+v` | `alt+v`, `ctrl+v` | Paste image or text |
| `app.session.new` |  |  | Start a new session |
| `app.session.tree` |  |  | Open session tree |
| `app.session.fork` |  |  | Fork current session |
| `app.session.resume` |  |  | Resume a session |
| `app.session.togglePath` | `ctrl+p` |  | Toggle session path display |
| `app.session.toggleSort` | `ctrl+s` |  | Toggle session sort mode |
| `app.session.toggleNamedFilter` | `ctrl+n` |  | Toggle named session filter |
| `app.session.rename` | `ctrl+r` |  | Rename session |
| `app.session.delete` | `ctrl+d` |  | Delete session |
| `app.session.deleteNoninvasive` | `ctrl+backspace` |  | Delete session when the search is empty |
| `app.model.select` | `ctrl+l` |  | Open model selector |
| `app.model.cycleForward` | `ctrl+p` |  | Cycle to next model |
| `app.model.cycleBackward` | `shift+ctrl+p` | `alt+p` | Cycle to previous model |
| `app.models.save` | `ctrl+s` |  | Save model selection |
| `app.thinking.cycle` | `shift+tab` |  | Cycle thinking level |
| `app.thinking.save` | `ctrl+s` |  | Save thinking level |
| `app.thinking.toggle` | `ctrl+t` |  | Toggle thinking blocks |
| `app.tools.expand` | `ctrl+o` |  | Toggle tool output |
| `app.message.copy` | `ctrl+x` |  | Copy message |
| `app.message.followUp` | `alt+enter` | `ctrl+q` | Queue follow-up message |
| `app.message.dequeue` | `alt+up` | `alt+q` | Restore queued messages |
| `app.tree.foldOrUp` | `ctrl+left`, `alt+left` |  | Fold tree branch or move up |
| `app.tree.unfoldOrDown` | `ctrl+right`, `alt+right` |  | Unfold tree branch or move down |
| `app.tree.editLabel` | `shift+l` |  | Edit tree label |
| `app.tree.toggleLabelTimestamp` | `shift+t` |  | Toggle tree label timestamps |
| `app.tree.filter.default` | `ctrl+d` |  | Tree filter: default |
| `app.tree.filter.noTools` | `ctrl+t` |  | Tree filter: hide tool results |
| `app.tree.filter.userOnly` | `ctrl+u` |  | Tree filter: user messages |
| `app.tree.filter.labeledOnly` | `ctrl+l` |  | Tree filter: labeled entries |
| `app.tree.filter.all` | `ctrl+a` |  | Tree filter: everything |
| `app.tree.filter.cycleForward` | `ctrl+o` |  | Next tree filter |
| `app.tree.filter.cycleBackward` | `shift+ctrl+o` |  | Previous tree filter |
| `app.models.enableAll` | `ctrl+a` |  | Enable all models |
| `app.models.clearAll` | `ctrl+x` |  | Clear all models |
| `app.models.toggleProvider` | `ctrl+p` |  | Toggle the provider's models |
| `app.models.reorderUp` | `alt+up` |  | Move model up |
| `app.models.reorderDown` | `alt+down` |  | Move model down |

## Editor, lists and scrolling

| Id | Keys | On Windows | Action |
|---|---|---|---|
| `tui.editor.cursorUp` | `up` |  | Move cursor up |
| `tui.editor.cursorDown` | `down` |  | Move cursor down |
| `tui.editor.historyPrevious` |  |  | Select previous prompt history entry |
| `tui.editor.historyNext` |  |  | Select next prompt history entry |
| `tui.editor.cursorLeft` | `left`, `ctrl+b` |  | Move cursor left |
| `tui.editor.cursorRight` | `right`, `ctrl+f` |  | Move cursor right |
| `tui.editor.cursorWordLeft` | `alt+left`, `ctrl+left`, `alt+b` |  | Move cursor word left |
| `tui.editor.cursorWordRight` | `alt+right`, `ctrl+right`, `alt+f` |  | Move cursor word right |
| `tui.editor.cursorLineStart` | `home`, `ctrl+a` |  | Move to line start |
| `tui.editor.cursorLineEnd` | `end`, `ctrl+e` |  | Move to line end |
| `tui.editor.jumpForward` | `ctrl+]` |  | Jump forward to character |
| `tui.editor.jumpBackward` | `ctrl+alt+]` |  | Jump backward to character |
| `tui.editor.pageUp` | `pageUp`, `ctrl+pageUp` |  | Page up |
| `tui.editor.pageDown` | `pageDown`, `ctrl+pageDown` |  | Page down |
| `tui.editor.deleteCharBackward` | `backspace`, `shift+backspace` |  | Delete character backward |
| `tui.editor.deleteCharForward` | `delete`, `shift+delete`, `ctrl+d` |  | Delete character forward |
| `tui.editor.deleteWordBackward` | `ctrl+w`, `alt+backspace` |  | Delete word backward |
| `tui.editor.deleteWordForward` | `alt+d`, `alt+delete` |  | Delete word forward |
| `tui.editor.deleteToLineStart` | `ctrl+u` |  | Delete to line start |
| `tui.editor.deleteToLineEnd` | `ctrl+k` |  | Delete to line end |
| `tui.editor.yank` | `ctrl+y` |  | Yank |
| `tui.editor.yankPop` | `alt+y` |  | Yank pop |
| `tui.editor.undo` | `ctrl+-` | `ctrl+z` (`alt+z` in WSL) | Undo |
| `tui.input.newLine` | `shift+enter`, `ctrl+j` |  | Insert newline |
| `tui.input.submit` | `enter` |  | Submit input |
| `tui.input.tab` | `tab` |  | Tab / autocomplete |
| `tui.input.copy` | `ctrl+c` |  | Copy selection |
| `tui.select.up` | `up` |  | Move selection up |
| `tui.select.down` | `down` |  | Move selection down |
| `tui.select.pageUp` | `pageUp` |  | Selection page up |
| `tui.select.pageDown` | `pageDown` |  | Selection page down |
| `tui.select.confirm` | `enter` |  | Confirm selection |
| `tui.select.cancel` | `escape`, `ctrl+c` |  | Cancel selection |
| `tui.altScreen.pageUp` | `pageUp` |  | Scroll viewport up one page |
| `tui.altScreen.pageDown` | `pageDown` |  | Scroll viewport down one page |
| `tui.altScreen.halfPageUp` |  |  | Scroll viewport up half a page |
| `tui.altScreen.halfPageDown` |  |  | Scroll viewport down half a page |
| `tui.altScreen.lineUp` |  |  | Scroll viewport up one line |
| `tui.altScreen.lineDown` |  |  | Scroll viewport down one line |
| `tui.altScreen.previousPrompt` | `ctrl+shift+up`, `ctrl+up` | `ctrl+up` | Jump to previous semantic prompt |
| `tui.altScreen.nextPrompt` | `ctrl+shift+down`, `ctrl+down` | `ctrl+down` | Jump to next semantic prompt |
| `tui.altScreen.search` | `ctrl+shift+f` | `ctrl+f` | Search the primary scroll view |
| `tui.altScreen.searchNext` | `enter`, `ctrl+g` |  | Select the next search match |
| `tui.altScreen.searchPrevious` | `shift+enter`, `ctrl+shift+g` |  | Select the previous search match |
| `tui.altScreen.searchClose` | `escape` |  | Close transcript search |
| `tui.altScreen.top` | `ctrl+home` |  | Scroll viewport to top |
| `tui.altScreen.bottom` | `ctrl+end` |  | Scroll viewport to bottom |
