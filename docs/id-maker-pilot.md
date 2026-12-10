# ID Maker canvas pilot

Open **Administration > ID Maker** as a system administrator. It opens in a separate window using the same session. Use the Debug smoke test below for offline tests with sample records. The separate window closes if the workstation locks, you sign out, or administrator access is lost; save template edits before leaving.

- Switch between Front and Back; choose portrait or landscape CR80. Orientation changes proportionally reposition and resize existing layers, so review placement afterward.
- Add text, shapes, approved logos or backgrounds, or student fields from the Layers panel. Select on the card or in the list. Drag the layer to move it, or drag one of eight edge and corner handles to resize. See **Canvas transform controls** below. The inspector shows only controls for the selected type of layer. Edit text and appearance directly; edit the current card value directly for a linked text layer, or choose a photo or signature under **Layer properties**. These changes do not write back to the student record. Use **Manage sources and saved media** for the existing save options. Template artwork can be replaced from its layer properties. Use **Show on card** to include or exclude a layer in the preview and PDF. Expand **Position and size** for exact placement or to lock the geometry. Changes preview immediately; use **Save template** to keep the layout. The arrow buttons change layer order; unlock a layer before deleting it.
- Open Student data to look up a name or student number and choose the photo and signature. Verify that the chosen student and both sides are correct. The app does not write back to student records.
- **Save template** stores your layout on this PC for the current KoAkademy site and school. Open **Local templates** to reopen, rename, duplicate, archive or restore. Use **Export template file** from the toolbar menu to back up or move a template to another PC. **Import** adds an existing KoAkademy JSON or supported CardDesiree CS MDS project to the local library automatically. Originals are not changed.
- Bound student data, photo, and signature are not saved. Do not add student information or images as static text/artwork. Use approved blank graphics. Opening another template replaces the in-memory layout; save it first if you want to keep it.
- On the installed or unpackaged Windows build, use **Create desktop shortcut** in the toolbar menu. The shortcut starts ID Maker in a standalone window. It uses the usual KoAkademy server profile, authentication, and administrator access.
- Export PDF saves both sides at actual CR80 size (53.98 x 85.60 mm in portrait, reversed in landscape), approximately 300 DPI. Preview exports are stamped SAMPLE and not for issue. Card PDFs may contain personal information; store and dispose of them per school policy.

## Canvas transform controls

- Drag inside a layer to move it. Use the eight edge and corner handles to resize; the opposite edge stays put.
- Hold **Ctrl** while dragging a text-layer handle to scale the font and box together. Ordinary drags keep the font size. The live readout includes the font size during the drag.
- In **Transform**, enable **Keep proportions** to preserve the width-to-height ratio. Hold **Shift** to temporarily reverse that setting. Hold **Alt** to resize around the layer center.
- **Snap to card center** shows pink guides as a layer snaps. **Center selected layer** centers on both axes at once.
- Click or Tab to the canvas, then use the arrow keys to nudge one card unit. Hold **Shift** for ten. **Esc** cancels an active drag. **Ctrl+Z** and **Ctrl+Y** undo and redo geometry and font-scale edits for the current card side. These do not undo wording or template changes.
- The live readout shows the selection's size in card units. The panel's **Position and size** section accepts exact values and protects locked layers. Guides and handles never print or export.

## Link a card to a student

1. Use **Find by name or student ID** (or **Ctrl+F**): type part of the name or student number, then choose the correct suggestion. ID Maker reads the name, student number (or LRN when no student number exists), program, year level and workspace school year. **Reload from KoAkademy** refreshes those fields and warns before replacing card-only edits.
2. If the student has a verified 1x1 JPG/PNG in KoAkademy Documents, it can be used without downloading it manually. A photo previously saved for that student on this PC takes priority. **Choose photo file** is the manual source.
3. Scan or capture the student's signature separately; a clear transparent PNG works best. Use **Choose signature file**. Verify the displayed record and card before clicking **Save signature on this PC** or **Save photo on this PC**. These encrypted copies are tied to the signed-in account, school, and student record and are available to that same Windows user and KoAkademy account on this PC. **Remove saved photo/signature** removes just the workstation copy.
4. The card fields pull **from KoAkademy into ID Maker**. Use **Save signature to KoAkademy** after the ID-card backend API is deployed. It sends a normalized PNG only after confirmation, and the server records the save. A card-only override never edits the student master record.
5. Never put a student's image in a reusable artwork layer. Keep student images in the bound Photo/Signature layers and use only approved blank layouts for template files.

## Record and review ID activity

Select a student before recording an action. **Record request** logs that someone requested a card. **Record card update** (Card workflow overflow) records a staff-confirmed change without saving an ID snapshot or overwriting student master data. **Export PDF** logs an export after the file is written. **Mark printed** is a separate staff confirmation and should only be used once a usable card comes out of the printer. The app never infers physical print success from a queued job.

**History** shows dates, action, and actor (server staff ID or workstation actor, as available). Server events are school-scoped; older events can be loaded in additional pages. If the API is missing or unreachable, the PC keeps encrypted workstation events and the interface labels them **This PC**. Workstation events are not automatically uploaded later and are not a replacement for the server audit. Check history before manually retrying an operation whose server response was lost.

On the backend, review the matching feature worktree and its `docs/student-id-card-api.md`. Production migration and deployment are separate steps. Verify using a test school and synthetic records before enabling staff use across PCs.

## Print directly

Select the student and choose **Print card** (or **Ctrl+P**). A two-sided design defaults to **Front and back (one card)** when the HiTi driver reports duplex support. **Send to printer** submits one Windows job, with the front on page 1 and the back on page 2. Both sides require the physical HiTi flipper; driver support alone does not confirm it is installed. Use **Flip on** to select the edge and check the first physical card's orientation. If the driver sends only the front, check **Printing preferences → Device Option** for **Front Side Image**, **Back Side Image**, and page order; the app preserves those vendor settings. **Front only** and **Back only** remain available for reprints. **Remember this printer on this PC** saves the queue without changing Windows' default. **Export PDF** remains available, and Offline Preview never submits a job.

The receipt shows the Windows job number and records submission on this PC. Check the physical card before selecting **Mark printed**. If Windows reports an error, inspect the queue first to avoid submitting a duplicate.

## Before retiring CardDesiree CS

Keep the existing templates and CardDesiree installation. Use approved blank artwork for front and back and recreate the editable layers. CardDesiree import converts supported layers and shows warnings for items that need manual review. It does not migrate the old student database, sample record fields, batch-print settings, webcam settings, encoding, or driver settings. Open the PDF, choose **Actual size / 100%** and **CR80 / Card** in the HiTi driver. Test one sample to check alignment and flip direction before deploying.

## Offline smoke test

Set KOAKADEMY_CAPTURE_TARGET=id-maker and KOAKADEMY_CAPTURE_DIR to a writable destination, then run the Debug build. It opens the designer with an offline fixture student, exercises both sides, verifies template serialization does not include the fixture's student fields, exercises live layer edits, visibility, locking, and linked data and media controls, captures the workspace, and validates portrait and landscape PDF dimensions.