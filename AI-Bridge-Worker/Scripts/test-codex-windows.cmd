@echo off
setlocal
where codex >nul 2>&1
if errorlevel 1 (
  echo Codex CLI not found in PATH.
  echo Set AI.CodexCLI.ExecutablePath in appsettings.json to codex.cmd or full path.
  exit /b 1
)
codex --version
codex exec --ephemeral --sandbox read-only --skip-git-repo-check "Answer exactly: AI Bridge Codex test OK"
