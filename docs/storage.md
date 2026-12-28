# The Storage page

**Storage** (under Manage) shows what fills the disks and deletes what is no longer needed: files and images that agents
shared, and what people pasted or dropped into terminals. Nothing is ever deleted automatically.

## What is where

| | Kept on | Folder |
|---|---|---|
| Shared files (`dam-tools share-file`) | the Manager | `/data/sessions/files/<conversation>/` |
| Shared images (`dam-tools share-image`) | the Manager | `/data/sessions/images/<conversation>/` |
| Uploads (pasted into or dropped on a terminal) | that terminal's Runner | `~/.deveagentmanager/uploads/` |

Conversations are part of a disk's bar but are not listed: they are deleted on the Sessions page, which adds up their
sizes per project and can show the largest first (`/sessions?sort=size`). On the Manager that is the saved history with
backups of the user's own conversations; on a Runner it is what the harnesses keep of every conversation there.

## Who sees and deletes what

Deleting needs more than reading: a share, also with write access, shows nothing here.

- A shared file or image belongs to the owner of its conversation. When that conversation was deleted it belongs to the
  owner of its agent, and when the agent is gone too, to who owns another conversation of that agent.
- An upload belongs to who sent it and to the owner of the conversation, agent or project it was sent to.
- An upload nobody is known for is shown to who manages its Runner.
- Conversation managers see everything that is known to be someone's, as everywhere else.

`GET /api/storage` lists the Manager's items and the Runners; `GET /api/storage/runners/{id}` lists one Runner's uploads,
so a slow or stopped Runner never holds up the page. `POST /api/storage/delete` takes at most 500 keys. A key names a
place, not a right: each is checked again, and one that can't be deleted doesn't stop the others. Shared files are
deleted 25 at a time under the session lock; everything over SSH happens outside it.

A file that was copied along with a conversation exists once per conversation. Within a project that is one row, with
the space all copies take, and they are deleted together.

## On the Runner

`Scripts/storage.py` lists, deletes and makes small pictures. It only handles names the Manager gives uploads
(`yyyyMMdd-HHmmss-xxxxxxxx.png`, or a folder of that name with one file), opens folders without following links and
never follows a link to a file. The Manager checks every name again, in both directions: a Runner's answer is untrusted.

Small pictures are made with `ffmpeg` where a Runner has it. Without it, images up to 1 MiB are shown as they are and
larger ones as an icon. The Manager itself never decodes images: they come from Runners.

## Which project an upload is for

`UploadIndex` keeps this in `/data/uploads.json`. A new upload is recorded when it arrives: who sent it, the agent, its
project and conversation. For uploads from before that, the Manager looks for their paths in its saved conversations,
in the background, the first time someone opens the page. That reads everything once (many gigabytes can take minutes;
the page shows how far it is) and afterwards only what was added, at most every 5 minutes. When several conversations
mention an upload, the oldest one that was in use when it was sent gets it. The file can be deleted: it is made again,
without who sent what.

## The filters

`StorageFilter` holds the logic, in the browser. An empty choice means all, and each filter's own numbers leave that
filter out, so they show what choosing something else would give. The sliders have fixed stops with small steps where
most files are; the histograms above them show the space used per step. Changing a filter clears the selection, so
nothing is deleted that is out of sight.

The colours are the same in every bar, the legend and the filters. Their order was checked for colour blindness against
both themes; check again before changing or adding one.

`DeveAgentManager.Tests/StorageTests.cs` and `DeveAgentManager.Tests/Browser/storage.mts` check all this.
