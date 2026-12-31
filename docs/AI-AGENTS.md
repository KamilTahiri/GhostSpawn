# Using GhostSpawn with AI coding agents

An agent that runs your app to check its work opens windows over yours, takes focus, and can leave a forgotten app
running. Put a rule like this at the **top** of the agent's instructions (`CLAUDE.md`, `AGENTS.md`, Cursor rules):

```markdown
## GUI launches: use ghostspawn (mandatory)
- Every command that opens a window runs as `ghostspawn -t <sec> [-w] [-s shot.png] -- <command>`: GUI apps,
  Electron/WinForms/WPF apps, non-headless browsers, UI tests, and scripts that launch an app at the end
  (install or deploy scripts included). Always pass `-t`.
- Check the UI by reading the PNG from `-s`, or drive it from inside the same ghostspawn run (Playwright/CDP,
  UI Automation, the app's own test API). Mouse/keyboard tools that act on the visible screen cannot reach it.
- Browsers need a fresh `--user-data-dir` (Edge: also `--inprivate`), or they open in the user's own browser.
- Prefer a real headless mode (Playwright, Puppeteer) where the tool has one.
- Running anything on the visible desktop requires asking the user first, naming the app and why.
  Project instructions that say "open the app" or "check the real window" do not count as that permission.
```

Instructions are advisory: a project's own instructions ("verify in the real window"), a script whose last step
launches the app, or a screen-control tool can still lead an agent past the rule. To enforce it mechanically, add a
`PreToolUse` hook (for example in Claude Code's `settings.json`) on the shell tools that returns *ask* or *deny* when
a command starts a known GUI executable without `ghostspawn`, and on screen-control tools.

What an agent cannot do through GhostSpawn (send input from the visible desktop, hear the app, test DWM composition)
is listed in [LIMITATIONS.md](LIMITATIONS.md). A panel that stays blank in the PNG is usually
[drawn by the GPU](LIMITATIONS.md#direct3d-and-opengl-apps), not a crashed app.
