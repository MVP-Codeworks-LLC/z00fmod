#!/bin/bash
# No args: attach to the live server console (detach with Ctrl-b d).
# With args: send them as one console command, e.g. ./console.sh status
if [ $# -eq 0 ]; then exec su cs2 -c "tmux attach -t cs2"; fi
su cs2 -c "tmux send-keys -t cs2 $(printf '%q' "$*") Enter"
