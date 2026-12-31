#!/bin/sh
# Runs a server that really goes down: up-and-down.sh <second of the period> <command...>
# By the clock and not by its own uptime, so two of these keep their distance for days.
PERIOD=${PERIOD:-600}
DOWN=${DOWN:-45}
at=$1
shift
while true; do
  up=$(( (PERIOD + at - $(date +%s) % PERIOD) % PERIOD ))
  [ "$up" -gt 0 ] && timeout -s INT "$up" "$@"
  echo "down for ${DOWN}s"
  sleep "$DOWN"
done
