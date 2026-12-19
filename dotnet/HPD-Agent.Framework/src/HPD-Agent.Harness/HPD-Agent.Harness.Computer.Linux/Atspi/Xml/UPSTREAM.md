# Upstream

`Accessible.xml` ... `Value.xml` (with `Table.xml`, `Hyperlink.xml` and `Registry.xml`) are the at-spi2-core D-Bus interface definitions
(`xml/` in GNOME/at-spi2-core), copied from the pinned snapshot in
HPD-Agent-InternalDocs `HPD-AI-Framework/Computer Harness/vocabulary/os-constants/atspi-xml`,
the same files the vocabulary is validated against.
`org.a11y.Bus.xml` (bus address and IsEnabled) and `org.freedesktop.DBus.xml`
(GetConnectionUnixProcessID) are hand-written: at-spi2-core does not ship them in `xml/`.
