# Upstream

`Accessible.xml` ... `Value.xml` (with `Table.xml`, `Hyperlink.xml`, `Registry.xml` and `Collection.xml`) are the at-spi2-core D-Bus interface definitions
(`xml/` in GNOME/at-spi2-core), copied from the pinned snapshot in
HPD-Agent-InternalDocs `HPD-AI-Framework/Computer Harness/vocabulary/os-constants/atspi-xml`,
the same files the vocabulary is validated against.
`org.a11y.Bus.xml` (bus address and IsEnabled) and `org.freedesktop.DBus.xml`
(GetConnectionUnixProcessID) are hand-written: at-spi2-core does not ship them in `xml/`.

## Known deviation

`Component.SetExtents` is declared `iiiiu` in at-spi2-core's XML, but the implementations take
`(iiii)u` (a struct of x, y, width, height, then the coordinate type): GTK's adaptor rejects the
flat form with `InvalidArgs`, and libatspi sends the struct. `AtspiBackend.SetExtentsAsync` writes
the struct by hand; the generated binding for it is not used.
