# Changelog

## 1.0.0 (2026-12-22)

### Changed

- Out of preview. The Marketplace no longer marks the extension as a preview, and GitHub lists new releases as the latest rather than pre-releases. Nothing else changed since 0.5.1.

## 0.5.1 (2026-12-21)

### Fixed

- Comparisons and merges now show the same bar for images from the web that weren't loaded, with **Show Images** and **Always Show**, and show them when **Show images from the web** is on. Before, they showed as broken pictures.
- **Compare with Last Commit** and other comparisons no longer fail with "The group or resource is not in the correct state" when an `.mdz` editor is already open.
- When an MDZip command fails, the full details now go to an **MDZip** pane in the Output window, for a bug report.

## 0.5.0 (2026-12-21)

### Added

- **Download Web Images…** (Tools > MDZip, and the **MDZip Contents** menu) copies a document's images from the web into the `.mdz`, so the file works offline. It asks first, can **Note where each one came from**, and lists any it couldn't get, with the reason. Adding a Markdown file that uses web images offers the same.
- Images from the web aren't loaded, to protect your privacy, and a bar across the top of the editor now says how many weren't. **Show Images** shows them in that document, and **Always Show** turns on **Show images from the web** in Tools > Options > MDZip, which the bar links to.
