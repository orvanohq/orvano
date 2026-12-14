#!/usr/bin/env bash
# The golden solution's server side: the topic and the template, made by the backend's own setup command.
set -euo pipefail
dart pub get
dart run bin/setup.dart
