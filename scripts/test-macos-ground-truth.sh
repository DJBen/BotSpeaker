#!/usr/bin/env bash
set -euo pipefail
REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
TEST_DIR="$(mktemp -d)"
trap 'rm -rf "$TEST_DIR"' EXIT
swiftc -parse-as-library "$REPO_ROOT/macOS/BotSpeaker/MeetingSlide.swift" \
    "$REPO_ROOT/macOS/BotSpeaker/RecallLocalSpeakerPreferences.swift" \
    "$REPO_ROOT/macOS/BotSpeaker/MeetingGroundTruth.swift" \
    "$REPO_ROOT/macOS/BotSpeaker/OrchestratedMeetingTemplate.swift" \
    "$REPO_ROOT/macOS/BotSpeaker/OrchestratedPlanFile.swift" \
    "$REPO_ROOT/macOS/Tests/MeetingGroundTruthTests.swift" -o "$TEST_DIR/ground-truth-tests"
cp "$REPO_ROOT/macOS/BotSpeaker/recall-slide-decks.json" "$TEST_DIR/"
cp "$REPO_ROOT/macOS/BotSpeaker/MeetingPlans/"*.json "$TEST_DIR/"
"$TEST_DIR/ground-truth-tests" "$REPO_ROOT/macOS/BotSpeaker/MeetingPlans"
