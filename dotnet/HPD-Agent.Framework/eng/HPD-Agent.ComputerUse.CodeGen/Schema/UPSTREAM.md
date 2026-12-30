# Upstream

The computer harness vocabularies are authored, validated and checked against
the OS metadata in HPD-AI/HPD-Agent-InternalDocs, under
`HPD-AI-Framework/Computer Harness/vocabulary` (`validate_vocabulary.py`,
`validate_physical.py`, `validate_window.py`). The files here are pinned copies; `SOURCES.lock` names
the source commit and each file's SHA-256.

- `accessibility-vocabulary.yaml`, `physical-vocabulary.yaml`, `window-vocabulary.yaml`: the specs.
- `atspi_role_numbers.txt`, `atspi_state_numbers.txt`: AT-SPI role and state numbers (at-spi2-core `atspi-constants.h`).
- `win32_virtual_keys.txt` (Win32 metadata), `x11_keysyms.txt` (xorgproto), `linux_evdev_codes.txt` (kernel uapi), `macos_virtual_keys.txt` (HIToolbox `Events.h`): native key names and values.
