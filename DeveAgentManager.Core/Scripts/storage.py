# The uploads folder of a Runner, for the Manager's Storage page (docs/storage.md). Run as: python3 - <command> [argument].
# Prints one JSON object. Never follows a symlink, and only touches names the Manager gives uploads.
import base64
import json
import os
import re
import shutil
import stat
import subprocess
import sys

HOME = os.path.expanduser('~')
BASE = os.path.join(HOME, '.deveagentmanager')
UPLOADS = os.path.join(BASE, 'uploads')
STAMP = r'\d{8}-\d{6}-[0-9a-f]{8}'
IMAGE = re.compile(STAMP + r'\.(?:png|jpg|gif|webp)\Z')
FOLDER = re.compile(STAMP + r'\Z')
FILE = re.compile(r'(?!\.{1,2}\Z)[A-Za-z0-9._-]{1,120}\Z')
MAX_LISTED = 50000
THUMBNAIL_SOURCE = 1024 * 1024
FOLDER_FLAGS = os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW


def tree_bytes(root):
    """What the files under a folder take, without following links out of it."""
    total, pending = 0, [root]
    while pending:
        try:
            with os.scandir(pending.pop()) as entries:
                for entry in entries:
                    try:
                        if entry.is_dir(follow_symlinks=False):
                            pending.append(entry.path)
                        elif entry.is_file(follow_symlinks=False):
                            total += entry.stat(follow_symlinks=False).st_size
                    except OSError:
                        pass
        except OSError:
            pass
    return total


def conversation_bytes():
    """The harnesses' own conversation files: of agents (each has its own folder) and of the Runner's user."""
    kept = {'claude': 'projects', 'codex': 'sessions', 'grok': 'sessions', 'pi': 'sessions'}
    folders = [os.path.join(HOME, '.claude', 'projects'), os.path.join(HOME, '.codex', 'sessions'),
               os.path.join(HOME, '.grok', 'sessions'), os.path.join(HOME, '.pi', 'agent', 'sessions')]
    runtime = os.path.join(BASE, 'agent-runtime')
    for owner in names(runtime):
        for agent in names(os.path.join(runtime, owner)):
            folders += [os.path.join(runtime, owner, agent, harness, folder) for harness, folder in kept.items()]
    # A harness folder that links to another one would count its files twice.
    return sum(tree_bytes(folder) for folder in {os.path.realpath(folder) for folder in folders if os.path.isdir(folder)})


def names(folder):
    try:
        return sorted(os.listdir(folder))
    except OSError:
        return []


def uploads():
    result = []
    for name in names(UPLOADS):
        path = os.path.join(UPLOADS, name)
        try:
            info = os.lstat(path)
            if IMAGE.match(name) and stat.S_ISREG(info.st_mode):
                result.append([name, info.st_size, int(info.st_mtime)])
            elif FOLDER.match(name) and stat.S_ISDIR(info.st_mode):
                for file in names(path):
                    inner = os.lstat(os.path.join(path, file))
                    if FILE.match(file) and stat.S_ISREG(inner.st_mode):
                        result.append([name + '/' + file, inner.st_size, int(inner.st_mtime)])
        except OSError:
            pass
        if len(result) >= MAX_LISTED:
            break
    return result


def listing():
    disk = shutil.disk_usage(BASE if os.path.isdir(BASE) else HOME)
    return {'total': disk.total, 'free': disk.free, 'conversations': conversation_bytes(), 'uploads': uploads()}


def split(name):
    """(folder or None, file) of an upload's name; None for anything else."""
    folder, slash, file = name.partition('/')
    if slash:
        return (folder, file) if FOLDER.match(folder) and FILE.match(file) else None
    return (None, name) if IMAGE.match(name) else None


def open_folder(folder, root):
    return os.open(folder, FOLDER_FLAGS, dir_fd=root)


def delete_one(name, root):
    """The bytes it freed; 0 when it was gone already."""
    parts = split(name)
    if parts is None:
        raise ValueError('Not an upload.')
    folder, file = parts
    try:
        parent = open_folder(folder, root) if folder else os.dup(root)
    except FileNotFoundError:
        return 0
    try:
        try:
            info = os.stat(file, dir_fd=parent, follow_symlinks=False)
            if not stat.S_ISREG(info.st_mode):
                raise ValueError('Not a file.')
            os.unlink(file, dir_fd=parent)
        except FileNotFoundError:
            return 0
    finally:
        os.close(parent)
    if folder:
        try:
            os.rmdir(folder, dir_fd=root)
        except OSError:
            pass  # Something else is in it.
    return info.st_size


def delete(wanted):
    deleted, failed = {}, {}
    try:
        root = os.open(UPLOADS, FOLDER_FLAGS)
    except FileNotFoundError:
        return {'deleted': {name: 0 for name in wanted}, 'failed': {}}
    try:
        for name in wanted:
            try:
                deleted[name] = delete_one(name, root)
            except (OSError, ValueError) as error:
                failed[name] = getattr(error, 'strerror', None) or str(error)
    finally:
        os.close(root)
    return {'deleted': deleted, 'failed': failed}


def thumbnail(name):
    """A small picture of an uploaded image: made with ffmpeg where a Runner has it, else the image when it is small."""
    if split(name) is None or '/' in name:
        return {}
    path = os.path.join(UPLOADS, name)
    fd = os.open(path, os.O_RDONLY | os.O_NOFOLLOW)
    with os.fdopen(fd, 'rb') as source:
        size = os.fstat(source.fileno()).st_size
        ffmpeg = shutil.which('ffmpeg')
        if ffmpeg:
            made = subprocess.run([ffmpeg, '-v', 'error', '-nostdin', '-i', path, '-frames:v', '1', '-vf',
                                   'scale=96:96:force_original_aspect_ratio=increase,crop=96:96', '-c:v', 'mjpeg', '-q:v', '5', '-f', 'image2pipe', 'pipe:1'],
                                  stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=15)
            if made.returncode == 0 and 0 < len(made.stdout) <= THUMBNAIL_SOURCE:
                return {'image': base64.b64encode(made.stdout).decode()}
        return {'image': base64.b64encode(source.read()).decode()} if size <= THUMBNAIL_SOURCE else {}


def main(command, argument=None):
    if command == 'list':
        return listing()
    value = json.loads(base64.b64decode(argument))
    if command == 'delete':
        return delete(value)
    if command == 'thumbnail':
        try:
            return thumbnail(value)
        except (OSError, subprocess.SubprocessError):
            return {}
    raise SystemExit('Unknown command.')


print(json.dumps(main(*sys.argv[1:])))
