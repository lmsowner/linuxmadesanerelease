# Community Edition release policy

Stable is the recommended default. Development, testing and integration run privately. Maintainers select a tested revision for optional Preview evaluation. Preview packages can include unpublished experimental changes and require explicit opt-in under the terms supplied with that build. Some changes may never ship. The target is regular Previews when useful changes pass review and Stable releases when validation is complete. Dates and support windows are not guaranteed.

Releases use major.minor.patch versions. For example, 1.8.0-preview.10 follows 1.8.0-preview.9. Release candidates such as 1.8.0-rc.1 use Preview. Stable 1.8.0 supersedes both. Development builds are internal.

Stable promotion requires explicit approval, a clean build of the selected CE source export, tests and verification of the matching tagged source and signed binaries before advertising the update. Tags use a v prefix. Critical security or reliability fixes may ship as a patch from the current Stable source without bringing in Preview changes. See [release notes](CHANGELOG.md) for migration requirements.

Check the [signed manifest and package](docs/RELEASES.md) for your channel and CPU. Upgrade only to a newer compatible build. Preview users may take a newer Stable. Switching channels alone does not install a package. Returning to Stable stops new Preview offers and may mean waiting until Stable catches up.

Keep independent backups. A failed start may allow a return to the previous application on a compatible schema. An older application may damage a newer database. Restoring an old snapshot discards changes since that snapshot. Use a tested recovery plan before restoring anything.

Only the latest Stable is the primary support target. Superseded or defective releases can be retired from download and update offers. Retirement does not change rights already granted. If a Preview is withdrawn, follow the advisory and use a newer corrected build or a verified recovery path. See [security reporting](SECURITY.md) and [support](SUPPORT.md).
