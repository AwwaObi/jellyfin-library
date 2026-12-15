#!/usr/bin/env python3
"""Publish completed uploads as new media files. Library files are never deleted: a replacement
sets the old video aside in the upload folder's "replaced" folder (see set_aside)."""

import concurrent.futures
import contextlib
import datetime
import errno
import json
import os
from pathlib import Path
import re
import shutil
import stat
import struct
import subprocess
import sys
import time
import uuid


DIR_FLAGS = os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW
READ_FLAGS = os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK
VIDEO = {'.mkv', '.mp4', '.m4v', '.avi', '.mov', '.webm', '.wmv', '.ts', '.m2ts', '.mpg', '.mpeg'}
ANIME = VIDEO | {'.srt', '.ass', '.nfo', '.jpg'}


def entry_name(value):
    # Names only reach file calls relative to a folder descriptor (never a shell or a unit file), so "%" as in
    # "100% ..." is a plain character here.
    return (isinstance(value, str) and value and not value.startswith('.')
            and not value.endswith((' ', '.')) and len(value.encode('utf-8')) <= 255
            and all(ord(c) >= 32 and c not in '\\/:' for c in value))


@contextlib.contextmanager
def directory(path, parent=None):
    fd = os.open(path, DIR_FLAGS, dir_fd=parent)
    try:
        yield fd
    finally:
        os.close(fd)


ACL_USER_OBJ, ACL_GROUP_OBJ, ACL_MASK, ACL_OTHER = 0x01, 0x04, 0x10, 0x20


def inherit_default_acl(target, folder, mode=0o644):
    """Give a file moved into folder the access ACL it would get if it had been created there.

    A new file inherits the folder's default ACL (setup adds entries for the share account and
    Jellyfin), limited by its mode; a renamed file does not, so the same rule is applied here.
    """
    try:
        default = os.getxattr(folder, 'system.posix_acl_default')
    except OSError as error:
        if error.errno in (errno.ENODATA, errno.ENOTSUP, errno.EOPNOTSUPP):
            return
        raise
    count, rest = divmod(len(default) - 4, 8)
    if count <= 0 or rest:
        return
    entries = [struct.unpack_from('<HHI', default, 4 + index * 8) for index in range(count)]
    has_mask = any(tag == ACL_MASK for tag, _, _ in entries)
    inherited = bytearray(default[:4])
    for tag, perm, ident in entries:
        if tag == ACL_USER_OBJ:
            perm &= (mode >> 6) & 7
        elif tag == ACL_OTHER:
            perm &= mode & 7
        elif tag == ACL_MASK or (tag == ACL_GROUP_OBJ and not has_mask):
            perm &= (mode >> 3) & 7
        inherited += struct.pack('<HHI', tag, perm, ident)
    os.setxattr(target, 'system.posix_acl_access', bytes(inherited))


@contextlib.contextmanager
def regular_file(name, folder):
    with os.fdopen(os.open(name, READ_FLAGS, dir_fd=folder), 'rb') as stream:
        info = os.fstat(stream.fileno())
        if not stat.S_ISREG(info.st_mode) or info.st_nlink != 1:
            raise ValueError('Expected a regular upload file.')
        yield stream, info


def publish(queue, payload, request, roots):
    library, parts, length = request['Library'], request['Parts'], request['Length']
    if not isinstance(library, str) or library not in roots:
        raise ValueError('Invalid library or file path.')
    kind, root = roots[library]
    # Shows: show/season/file. Movies: movie/file.
    if not isinstance(parts, list) or len(parts) != (3 if kind == 'tv' else 2):
        raise ValueError('Invalid library or file path.')
    if not all(entry_name(part) for part in parts) or type(length) is not int or length <= 0:
        raise ValueError('Invalid file name or size.')
    if Path(parts[-1]).suffix.lower() not in (ANIME if kind == 'tv' else VIDEO):
        raise ValueError('Unsupported media format.')

    with regular_file(payload, queue) as (source, initial), contextlib.ExitStack() as stack:
        if initial.st_size != length:
            raise ValueError('The uploaded file size does not match.')
        parent = stack.enter_context(directory(root))
        # New folders and files take the owner of the folder they are created in,
        # so the media apps and the server's user can still rename or remove them.
        for part in parts[:-1]:
            owner = os.fstat(parent)
            try:
                os.mkdir(part, 0o755, dir_fd=parent)
                os.chown(part, owner.st_uid, owner.st_gid, dir_fd=parent, follow_symlinks=False)
            except FileExistsError:
                pass
            parent = stack.enter_context(directory(part, parent))
        owner = os.fstat(parent)
        name = parts[-1]
        replace = request.get('Replace')
        # Resync: a subtitle synced to its video's audio takes the place of that same subtitle (only a regular
        # subtitle file of exactly this name; never a video, never together with Replace).
        resync = request.get('Resync') is True
        if resync:
            if replace is not None or Path(name).suffix.lower() not in SUBTITLES:
                raise ValueError('Only a subtitle can be synced in place.')
            if not stat.S_ISREG(os.stat(name, dir_fd=parent, follow_symlinks=False).st_mode):
                raise ValueError('The subtitle to sync is not a regular file.')
        elif replace is not None:
            check_replace(parent, replace, name)
        elif any(existing.casefold() == name.casefold() for existing in os.listdir(parent)):
            raise FileExistsError('The library file already exists.')
        temporary = '.jellyfin-' + uuid.uuid4().hex + '.incoming'
        try:
            # Same drive: the upload is moved into place, which takes no time whatever its size.
            os.rename(payload, temporary, src_dir_fd=queue, dst_dir_fd=parent)
            moved = True
        except OSError as error:
            if error.errno != errno.EXDEV:
                raise
            moved = False
        try:
            if moved:
                # It must still be the very file checked above, unchanged, before it joins the library.
                placed = os.stat(temporary, dir_fd=parent, follow_symlinks=False)
                after = os.fstat(source.fileno())
                if ((placed.st_dev, placed.st_ino) != (initial.st_dev, initial.st_ino) or after.st_size != length
                        or after.st_mtime_ns != initial.st_mtime_ns or after.st_nlink != 1):
                    raise ValueError('Upload changed during transfer.')
                os.fchown(source.fileno(), owner.st_uid, owner.st_gid)
                os.fchmod(source.fileno(), 0o644)
                inherit_default_acl(source.fileno(), parent)
            else:
                fd = os.open(temporary, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, 0o644, dir_fd=parent)
                with os.fdopen(fd, 'wb') as target:
                    os.fchown(target.fileno(), owner.st_uid, owner.st_gid)
                    shutil.copyfileobj(source, target, 1024 * 1024)
                    after = os.fstat(source.fileno())
                    if target.tell() != length or after.st_mtime_ns != initial.st_mtime_ns:
                        raise ValueError('Upload changed during transfer.')
                    target.flush()
                    os.fsync(target.fileno())
            undo = set_aside(queue, parent, replace, name) if replace is not None else None
            try:
                if resync:
                    os.rename(temporary, name, src_dir_fd=parent, dst_dir_fd=parent)
                else:
                    os.link(temporary, name, src_dir_fd=parent, dst_dir_fd=parent, follow_symlinks=False)
            except BaseException:
                if undo:
                    undo()
                raise
        finally:
            try:
                os.unlink(temporary, dir_fd=parent)
            except FileNotFoundError:
                pass


SUBTITLES = {'.srt', '.ass', '.ssa', '.vtt', '.sub', '.idx'}
PICTURES = ('.nfo', '.jpg', '.jpeg', '.png', '.webp', '-thumb.jpg', '-thumb.jpeg', '-thumb.png', '-thumb.webp')


def check_replace(parent, old, name):
    """A replacement swaps one video for another in the same folder; nothing else in it may be in the way."""
    if not entry_name(old) or Path(old).suffix.lower() not in VIDEO or Path(name).suffix.lower() not in VIDEO:
        raise ValueError('Invalid file to replace.')
    info = os.stat(old, dir_fd=parent, follow_symlinks=False)
    if not stat.S_ISREG(info.st_mode):
        raise ValueError('The file to replace is not a regular file.')
    if name.casefold() != old.casefold() and any(existing.casefold() == name.casefold() for existing in os.listdir(parent)):
        raise FileExistsError('The library file already exists.')


def set_aside(queue, parent, old, name):
    """Moves the old video out of the library into the upload folder's "replaced" folder (nothing is
    deleted) and renames its subtitles to the new video's name, so they stay with the episode. Its .nfo
    and pictures are kept when the name stays the same, and set aside with it otherwise (the new video
    gets its own). Returns a function that puts everything back."""
    old_base, new_base = Path(old).stem, Path(name).stem
    try:
        os.mkdir('replaced', 0o750, dir_fd=queue)
    except FileExistsError:
        pass
    done = []
    with directory('replaced', queue) as replaced:
        # The name records when it was set aside; purge_replaced deletes it after KEEP_REPLACED_DAYS.
        trash = f'{int(time.time())}-{uuid.uuid4().hex}'
        os.mkdir(trash, 0o750, dir_fd=replaced)
    trash_path = os.path.join('replaced', trash)

    def undo():
        for kind, first, second in reversed(done):
            with contextlib.suppress(OSError):
                if kind == 'aside':
                    with directory(trash_path, queue) as folder:
                        os.rename(second, first, src_dir_fd=folder, dst_dir_fd=parent)
                else:
                    os.rename(second, first, src_dir_fd=parent, dst_dir_fd=parent)

    try:
        with directory(trash_path, queue) as folder:
            aside = [old]
            if old_base.casefold() != new_base.casefold():
                aside += [entry for entry in os.listdir(parent) if entry.casefold() in
                          {(old_base + suffix).casefold() for suffix in PICTURES}]
            for entry in aside:
                os.rename(entry, entry, src_dir_fd=parent, dst_dir_fd=folder)
                done.append(('aside', entry, entry))
        if old_base != new_base:
            existing = {entry.casefold() for entry in os.listdir(parent)}
            for entry in sorted(os.listdir(parent)):
                if (entry.startswith(old_base + '.') and Path(entry).suffix.lower() in SUBTITLES):
                    renamed = new_base + entry[len(old_base):]
                    # A subtitle already named for the new video is kept as it is; the old one stays too.
                    if renamed.casefold() in existing:
                        continue
                    os.rename(entry, renamed, src_dir_fd=parent, dst_dir_fd=parent)
                    existing.add(renamed.casefold())
                    done.append(('rename', entry, renamed))
    except BaseException:
        undo()
        raise
    return undo


KEEP_REPLACED_DAYS = 1


def purge_replaced(queue, now=None):
    """Deletes old videos set aside by a replacement once they are KEEP_REPLACED_DAYS old.

    This is the only deletion this program makes, and it is held to one place: folders directly in
    <upload folder>/replaced whose name this program gave them (<seconds>-<32 hex>). Inside one, only
    regular files are deleted; a subfolder, link or anything else is left, and then the folder stays
    too. Nothing is followed out of that folder (every step goes through its descriptor, no links)."""
    now = time.time() if now is None else now
    try:
        replaced = os.open('replaced', DIR_FLAGS, dir_fd=queue)
    except FileNotFoundError:
        return
    with _fd(replaced):
        for name in os.listdir(replaced):
            match = re.fullmatch(r'(\d{9,11})-[0-9a-f]{32}', name)
            if not match or now - int(match.group(1)) < KEEP_REPLACED_DAYS * 86400:
                continue
            try:
                folder = os.open(name, DIR_FLAGS, dir_fd=replaced)
            except OSError:
                continue
            with _fd(folder):
                for entry in os.listdir(folder):
                    with contextlib.suppress(OSError):
                        if stat.S_ISREG(os.stat(entry, dir_fd=folder, follow_symlinks=False).st_mode):
                            os.unlink(entry, dir_fd=folder)
            try:
                os.rmdir(name, dir_fd=replaced)
            except OSError:
                pass


@contextlib.contextmanager
def _fd(fd):
    try:
        yield fd
    finally:
        os.close(fd)


# --- Subtitle sync on the server (alass beside this file, ffmpeg from Jellyfin or the system) -------------
# An upload marked Sync (a subtitle, with the name of its video in the same folder) is timed to that video's
# audio here, where the video is on a local disk. Several run at once; each upload's receipt is written when
# its own sync ends. A subtitle is only moved in time, never stretched, and never made to end after the video.
SUBTITLE_SYNC_TYPES = {'.srt', '.ass'}
HERE = os.path.dirname(os.path.abspath(__file__))
ALASS = os.path.join(HERE, 'alass-linux64')


def find_tool(name):
    for path in (os.path.join('/usr/lib/jellyfin-ffmpeg', name), shutil.which(name) or ''):
        if path and os.path.isfile(path) and os.access(path, os.X_OK):
            return path
    return None


FFMPEG, FFPROBE = find_tool('ffmpeg'), find_tool('ffprobe')
SYNC_PROBLEM = (None if os.access(ALASS, os.X_OK) and FFMPEG and FFPROBE else
                'alass-linux64 is missing beside publish-media.py' if not os.access(ALASS, os.X_OK) else
                'ffmpeg and ffprobe were not found (apt install ffmpeg)')
SYNC_WORKERS = max(2, min(8, os.cpu_count() or 2))


def subtitle_span(path):
    """First and last cue times of an .ass or .srt file, in seconds, or None."""
    with open(path, 'rb') as handle:
        text = handle.read().decode('utf-8-sig', 'replace')
    first, last = None, 0.0
    for match in re.finditer(r'^(?:Dialogue:\s*\d+,(\d+):(\d+):(\d+(?:\.\d+)?),(\d+):(\d+):(\d+(?:\.\d+)?)'
                             r'|(\d+):(\d+):(\d+(?:[.,]\d+)?)\s*-->\s*(\d+):(\d+):(\d+(?:[.,]\d+)?))', text, re.M):
        values = [v for v in match.groups() if v is not None]
        start = int(values[0]) * 3600 + int(values[1]) * 60 + float(values[2].replace(',', '.'))
        end = int(values[3]) * 3600 + int(values[4]) * 60 + float(values[5].replace(',', '.'))
        first = start if first is None else min(first, start)
        last = max(last, end)
    return (first, last) if first is not None else None


def video_seconds(path):
    try:
        out = subprocess.run([FFPROBE, '-v', 'error', '-show_entries', 'format=duration', '-of', 'csv=p=0', path],
                             stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=120).stdout
        return float(out.decode().strip().splitlines()[0])
    except (OSError, ValueError, IndexError, subprocess.SubprocessError):
        return 0.0


def sync_target(data, roots):
    """The (folder, subtitle, video) a Sync upload asks for, or None."""
    if SYNC_PROBLEM or not isinstance(data, dict) or data.get('Sync') is not True:
        return None
    video, parts, library = data.get('Video'), data.get('Parts'), data.get('Library')
    if (not entry_name(video) or Path(video).suffix.lower() not in VIDEO or not isinstance(parts, list) or not parts
            or Path(parts[-1]).suffix.lower() not in SUBTITLE_SYNC_TYPES or library not in roots):
        return None
    root = os.path.realpath(roots[library][1])
    folder = os.path.realpath(os.path.join(root, *parts[:-1]))
    if not folder.startswith(root + os.sep):
        return None
    return folder, parts[-1], video


def sync_subtitle(folder, name, video):
    """Times the subtitle to the video; returns a short note (shown by the app)."""
    subtitle, movie = os.path.join(folder, name), os.path.join(folder, video)
    for path in (subtitle, movie):
        if not stat.S_ISREG(os.lstat(path).st_mode):
            raise ValueError('not a regular file')
    temporary = os.path.join(folder, '.jellyfin-sync-' + uuid.uuid4().hex + Path(name).suffix.lower())
    environment = dict(os.environ, ALASS_FFMPEG_PATH=FFMPEG, ALASS_FFPROBE_PATH=FFPROBE)
    try:
        run = subprocess.run([ALASS, '--disable-fps-guessing', '--split-penalty', '20', movie, subtitle, temporary],
                             env=environment, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=900)
        output = run.stdout.decode('utf-8', 'replace')
        if run.returncode != 0 or not os.path.isfile(temporary) or os.path.getsize(temporary) == 0:
            lines = [line for line in output.splitlines() if line.strip()]
            return 'not synced: ' + (lines[-1][:200] if lines else 'alass failed')
        before, after = subtitle_span(subtitle), subtitle_span(temporary)
        if before and after:
            length = before[1] - before[0]
            if abs((after[1] - after[0]) - length) > max(5, 0.02 * length):
                return 'not synced: it would stretch the subtitle'
            duration = video_seconds(movie)
            if duration and after[1] > duration + 30:
                return 'not synced: it would end after the video'
        shifts = re.findall(r'shifted block of (\d+) subtitles .* by (-?)(\d+):(\d+):([\d.]+)', output)
        if not shifts:
            return 'already in sync'
        info = os.stat(subtitle)
        os.chown(temporary, info.st_uid, info.st_gid)
        os.chmod(temporary, stat.S_IMODE(info.st_mode))
        os.replace(temporary, subtitle)
        count, sign, hours, minutes, seconds = max(shifts, key=lambda shift: int(shift[0]))
        moved = (int(hours) * 3600 + int(minutes) * 60 + float(seconds)) * (-1 if sign else 1)
        return 'synced %+.1fs' % moved + (' (%d parts)' % len(shifts) if len(shifts) > 1 else '')
    finally:
        try:
            os.unlink(temporary)
        except FileNotFoundError:
            pass


def write_capabilities(queue):
    """server-sync.json tells the app whether this server syncs subtitles (if not, the app syncs them itself),
    and when this service last started (the app names it when uploads stop being published). Written at the
    start of a run only: a write as the run ends could start the service again, and again."""
    temporary = '.capabilities-' + uuid.uuid4().hex
    fd = os.open(temporary, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, 0o644, dir_fd=queue)
    started = datetime.datetime.now(datetime.timezone.utc).strftime('%Y-%m-%dT%H:%M:%SZ')
    with os.fdopen(fd, 'w', encoding='utf-8') as out:
        json.dump({'Sync': SYNC_PROBLEM is None, 'Workers': SYNC_WORKERS, 'Problem': SYNC_PROBLEM, 'Started': started}, out)
    os.replace(temporary, 'server-sync.json', src_dir_fd=queue, dst_dir_fd=queue)


def process(folder, roots):
    with directory(folder) as queue:
        # Clearing old replaced videos never stops uploads from being published.
        try:
            purge_replaced(queue)
        except OSError as error:
            print(f'Old replaced videos were not cleared: {error}', file=sys.stderr)
        try:
            write_capabilities(queue)
        except OSError as error:
            print(f'server-sync.json was not written: {error}', file=sys.stderr)
        seen = set()
        with concurrent.futures.ThreadPoolExecutor(SYNC_WORKERS) as pool:
            syncing = []
            last_look = False
            while True:
                # Repeat until a pass finds nothing new and no sync is running, so uploads finished during a run
                # are not left waiting.
                pending = [name for name in sorted(os.listdir(queue))
                           if name not in seen and re.fullmatch(r'[a-f0-9]{32}\.ready', name)]
                syncing = [job for job in syncing if not job.done()]
                if not pending and not syncing:
                    # One more look a few seconds later: a request queued while this run ends starts no new run
                    # (systemd folds it into this one), so it would wait for the slow timer.
                    if last_look:
                        return
                    last_look = True
                    time.sleep(3)
                    continue
                last_look = False
                if not pending:
                    time.sleep(1)
                    continue
                for request in pending:
                    seen.add(request)
                    job = handle(queue, request, roots, pool)
                    if job is not None:
                        syncing.append(job)


def handle(queue, request, roots, pool=None):
    key = request[:-6]
    payload = key + '.upload'
    data = None
    try:
        with regular_file(request, queue) as (descriptor, info):
            if info.st_size > 8192:
                raise ValueError('Upload request is too large.')
            data = json.load(descriptor)
            publish(queue, payload, data, roots)
        message = 'OK'
    except (OSError, ValueError, KeyError, TypeError, RecursionError) as error:
        print(f'{key}: {error}', file=sys.stderr)
        message = 'ERROR: ' + str(error)
    target = sync_target(data, roots) if message == 'OK' and pool is not None else None
    if target:
        return pool.submit(finish_sync, queue, key, request, payload, target)
    finish(queue, key, request, payload, message)
    return None


def finish_sync(queue, key, request, payload, target):
    try:
        note = sync_subtitle(*target)
    except Exception as error:  # the subtitle is placed either way; only its timing is left as it was
        note = 'not synced: ' + str(error)
    finish(queue, key, request, payload, 'OK\t' + note)


def finish(queue, key, request, payload, message):
    receipt = '.receipt-' + uuid.uuid4().hex
    fd = os.open(receipt, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, 0o644, dir_fd=queue)
    with os.fdopen(fd, 'w', encoding='utf-8') as result:
        result.write(message)
    os.replace(receipt, key + '.result', src_dir_fd=queue, dst_dir_fd=queue)
    for item in (request, payload):
        try:
            os.unlink(item, dir_fd=queue)
        except (FileNotFoundError, IsADirectoryError):
            pass

if __name__ == '__main__':
    spool, *rest = sys.argv[1:]
    # Arguments after the spool: label kind path, once per library.
    roots = {rest[i]: (rest[i + 1], rest[i + 2]) for i in range(0, len(rest) - len(rest) % 3, 3)}
    process(spool, roots)
