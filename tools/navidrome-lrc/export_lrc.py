#!/usr/bin/env python3
"""가사 서버의 가사를 Navidrome 곡 옆 `.lrc` 사이드카로 동기화한다 (Oracle 호스트, ubuntu 권한).

동작
- 곡 목록: Navidrome DB(media_file)를 읽기 전용으로 읽는다.
- 첫 매칭: 가사 서버 GET /musebase/v1/lyrics (서버의 정규화·매칭 규칙을 그대로 쓴다).
  곡 → 서버 key·revision을 상태 파일에 기록한다.
- 이후 동기화: lyrics.db를 읽기 전용으로 열어 key별 revision만 비교한다. API는 부르지 않는다.
  · revision이 바뀌었으면 사이드카를 다시 쓴다(번역이 늘거나 사용자가 고친 경우).
  · key가 사라졌으면(서버에서 삭제) 우리가 만든 사이드카를 지운다.
- 미스(서버에 가사가 없는 곡)는 매번 다시 묻지 않는다. 서버에 새로 들어오거나 바뀐 항목의
  제목이 그 곡 제목과 겹칠 때만 다시 묻고, 30일마다 한 번 전체 재시도한다.
  (API 조회는 서버 조회 기록·히트율에 남기 때문에 미스를 반복해서 묻지 않는다.)
- 출력 형식: 원문 줄 바로 아래에 같은 타임스탬프로 번역(기본 ko) 줄. 중국어 [tr] 줄과
  가라오케 인라인 태그는 버린다. 원문과 같은 번역 줄은 생략한다.
- 안전: 머리 표식(`[by:musebase-export]`)이 있는 파일만 덮어쓰거나 지운다. 직접 넣은 .lrc는 건드리지 않는다.

사용 예
  python3 export_lrc.py --dry-run            # 바뀔 내용만 본다 (상태 파일도 저장 안 함)
  python3 export_lrc.py                      # 동기화
  python3 export_lrc.py --paths "A.mp3"      # 지정한 곡만 (상태 파일은 갱신)
  python3 export_lrc.py --retry-misses       # 미스 전부 다시 묻는다
마운트 점검: 실행 끝에 컨테이너가 사이드카를 볼 수 있는지 확인한다(쓴 파일이 있으면 그것, 없으면 이전에
  내보낸 곡 하나). 못 보면 /music 마운트가 낡은 것이므로 navidrome 컨테이너를 재시작하고 다시 확인한다
  (--no-restart면 경고만). 이 일이 일어나면 로그에 WARNING/RESTARTED가 남는다.
종료 코드: 0 정상 / 2 컨테이너가 사이드카를 못 본다(재시작 후에도) / 1 그 밖의 오류
"""
import argparse, datetime, json, os, re, subprocess, sys, time, urllib.error, urllib.parse, urllib.request

ND_DB = "/var/lib/docker/volumes/navidrome_navidrome-data/_data/navidrome.db"
LYRICS_DB = "/var/lib/musebase/lyrics.db"
MUSIC_ROOT = "/srv/music"                   # 컨테이너의 /music
CONTAINER = "navidrome"
API = "http://127.0.0.1:5180/musebase/v1/lyrics"
STATE = os.path.expanduser("~/.local/state/musebase-lrc/state.json")
MARK = "[by:musebase-export]"
FULL_RETRY_DAYS = 30

TS = re.compile(r"^((?:\[\d+:\d+(?:[.:]\d+)?\])+)(.*)$")
INLINE = re.compile(r"<\d+:\d+(?:[.:]\d+)?>")
TAG_LANG = re.compile(r"^\[tr:([^\]]+)\](.*)$")
NORM = re.compile(r"[\W_]+")


def now():
    return datetime.datetime.now(datetime.timezone.utc).isoformat(timespec="seconds")


def sh(args):
    return subprocess.run(args, capture_output=True, text=True, check=True).stdout


def token():
    out = sh(["sudo", "-n", "grep", "-E", "^MUSEBASE_TOKEN=", "/etc/musebase/server.env"]).strip()
    return out.split("=", 1)[1].strip().strip('"').strip("'")


def nd_songs():
    out = sh(["sudo", "-n", "sqlite3", "-readonly", "-separator", "\t", ND_DB,
              "select path,title,artist from media_file order by path;"])
    for line in out.splitlines():
        p = line.split("\t")
        if len(p) == 3:
            yield p[0], p[1], p[2]


def lyrics_table():
    """key -> {rev, title, lrc}. 서버 DB는 읽기 전용으로만 연다."""
    out = sh(["sudo", "-n", "sqlite3", "-readonly", "-json", LYRICS_DB,
              "select key,revision,title,lrc from lyrics;"])
    rows = json.loads(out) if out.strip() else []
    return {r["key"]: {"rev": r["revision"], "title": r["title"], "lrc": r["lrc"]} for r in rows}


def fetch(tok, title, artist):
    url = API + "?" + urllib.parse.urlencode({"title": title, "artist": artist})
    req = urllib.request.Request(url, headers={"Authorization": "Bearer " + tok,
                                               "X-Musebase-Device": "navidrome-export"})
    try:
        with urllib.request.urlopen(req, timeout=15) as r:
            return json.load(r)
    except urllib.error.HTTPError as e:
        if e.code == 404:
            return None
        raise


def convert(lrc, lang="ko"):
    """확장 LRC → 원문 + 번역(lang) 줄을 같은 타임스탬프로 인접시킨 평범한 LRC. 가사 줄이 없으면 None."""
    head, body, tr = [], [], {}
    for raw in lrc.splitlines():
        line = raw.strip()
        if not line:
            continue
        m = TS.match(line)
        if not m:
            if line.startswith("[") and not line.startswith("[by:"):
                head.append(line)           # [ti:][ar:][al:][length:] 등
            continue
        stamps, rest = m.group(1), m.group(2)
        if rest.startswith("[tr"):
            t = TAG_LANG.match(rest)
            if t and t.group(1) == lang:
                tr[stamps] = INLINE.sub("", t.group(2)).strip()
            continue                         # [tr](중국어 등)·다른 언어는 버린다
        if re.match(r"^\[[^\]]*\]", rest):   # 알 수 없는 태그 줄
            continue
        body.append((stamps, INLINE.sub("", rest).strip()))
    if not body:
        return None
    out = head + [MARK]
    for stamps, text in body:
        out.append(stamps + text)
        t = tr.get(stamps)
        if t and t != text:
            out.append(stamps + t)
    return "\n".join(out) + "\n"


def dst_of(path):
    return os.path.join(MUSIC_ROOT, os.path.splitext(path)[0] + ".lrc")


def is_ours(dst):
    try:
        with open(dst, encoding="utf-8", errors="replace") as f:
            return MARK in f.read(4096)
    except FileNotFoundError:
        return False


def norm(s):
    return NORM.sub("", s.casefold())


def load_state():
    try:
        with open(STATE, encoding="utf-8") as f:
            s = json.load(f)
    except FileNotFoundError:
        s = {}
    s.setdefault("songs", {})      # path -> {key, rev}
    s.setdefault("misses", {})     # path -> 시각
    s.setdefault("seen", {})       # key -> 지난 실행에서 본 revision
    s.setdefault("full_retry", "")
    return s


def save_state(s):
    os.makedirs(os.path.dirname(STATE), exist_ok=True)
    tmp = STATE + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(s, f, ensure_ascii=False)
    os.replace(tmp, STATE)


def write_lrc(dst, text, dry):
    if dry:
        return
    os.makedirs(os.path.dirname(dst), exist_ok=True)
    with open(dst, "w", encoding="utf-8", newline="\n") as f:
        f.write(text)


def container_sees(rel_lrc):
    r = subprocess.run(["sudo", "-n", "docker", "exec", CONTAINER, "test", "-f", "/music/" + rel_lrc])
    return r.returncode == 0


def ensure_visible(wrote, st, restart):
    """컨테이너가 사이드카를 볼 수 있는지 확인한다. 못 보면(/music 마운트가 낡음) 컨테이너를 재시작한다.
    확인 대상: 이번에 쓴 파일, 없으면 이전에 내보낸 곡 하나. 반환: 0 정상 / 2 여전히 못 봄."""
    probe = wrote[-1] if wrote else None
    if probe is None:
        for p in st["songs"]:
            rel = os.path.splitext(p)[0] + ".lrc"
            if os.path.exists(os.path.join(MUSIC_ROOT, rel)):
                probe = rel
                break
    if probe is None or container_sees(probe):
        return 0
    if not restart:
        print(f"WARNING 컨테이너가 사이드카를 못 본다: /music/{probe} (/music 마운트가 낡음). "
              f"docker restart {CONTAINER} 필요", file=sys.stderr)
        return 2
    print(f"WARNING 컨테이너가 사이드카를 못 본다: /music/{probe} → /music 마운트가 낡아 {CONTAINER}를 재시작한다",
          file=sys.stderr)
    subprocess.run(["sudo", "-n", "docker", "restart", CONTAINER], capture_output=True)
    for _ in range(12):                      # 최대 ~60초: 마운트가 다시 붙고 파일이 보일 때까지
        time.sleep(5)
        if container_sees(probe):
            print(f"RESTARTED {CONTAINER}: 재시작 후 사이드카가 보인다", file=sys.stderr)
            return 0
    print(f"ERROR 재시작했지만 여전히 못 본다: /music/{probe}", file=sys.stderr)
    return 2


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--no-restart", action="store_true", help="마운트가 낡아도 컨테이너를 재시작하지 않는다(경고만)")
    ap.add_argument("--dry-run", action="store_true")
    ap.add_argument("--paths", nargs="+", help="Navidrome 상대 경로로 지정한 곡만")
    ap.add_argument("--retry-misses", action="store_true", help="미스를 전부 다시 묻는다")
    ap.add_argument("--lang", default="ko")
    a = ap.parse_args()

    st = load_state()
    lyr = lyrics_table()
    tok = None

    # 서버에서 새로 생기거나 revision이 바뀐 항목 — 미스 재시도 후보를 좁히는 데 쓴다.
    changed = [k for k, v in lyr.items() if st["seen"].get(k) != v["rev"]]
    changed_titles = [norm(lyr[k]["title"]) for k in changed if len(norm(lyr[k]["title"])) >= 2]
    full_retry = a.retry_misses
    if not st["full_retry"]:
        st["full_retry"] = now()
    else:
        age = datetime.datetime.now(datetime.timezone.utc) - datetime.datetime.fromisoformat(st["full_retry"])
        if age.days >= FULL_RETRY_DAYS:
            full_retry = True

    songs = list(nd_songs())
    if a.paths:
        want = set(a.paths)
        songs = [s for s in songs if s[0] in want]
    in_nd = {s[0] for s in songs}

    cnt = {"new": 0, "updated": 0, "same": 0, "removed": 0, "miss": 0, "skipped_miss": 0, "foreign": 0}
    wrote = []

    for path, title, artist in songs:
        dst = dst_of(path)
        rel = os.path.splitext(path)[0] + ".lrc"
        rec = st["songs"].get(path)

        if rec:                                        # 이미 내보낸 곡: DB의 revision만 비교
            cur = lyr.get(rec["key"])
            if cur is None:                            # 서버에서 삭제됨
                if is_ours(dst):
                    print(f"REMOVE  {path}")
                    if not a.dry_run:
                        os.remove(dst)
                cnt["removed"] += 1
                st["songs"].pop(path, None)
            elif cur["rev"] != rec["rev"]:
                text = convert(cur["lrc"], a.lang)
                if text and (is_ours(dst) or not os.path.exists(dst)):
                    print(f"UPDATE  {artist} - {title}  rev {rec['rev']} -> {cur['rev']}")
                    write_lrc(dst, text, a.dry_run)
                    wrote.append(rel)
                    rec["rev"] = cur["rev"]
                    cnt["updated"] += 1
                else:
                    cnt["same"] += 1
            else:
                cnt["same"] += 1
            continue

        # 상태에 없는 곡: 새 곡이거나 이전에 미스였다.
        if path in st["misses"] and not full_retry:
            t = norm(title)
            if not any(ct in t or t in ct for ct in changed_titles if t):
                cnt["skipped_miss"] += 1
                continue

        if os.path.exists(dst) and not is_ours(dst):   # 직접 넣은 가사 — 건드리지 않는다
            cnt["foreign"] += 1
            continue

        tok = tok or token()
        e = fetch(tok, title, artist)
        if not e or e.get("key") not in lyr:
            st["misses"][path] = now()
            cnt["miss"] += 1
            continue
        text = convert(lyr[e["key"]]["lrc"], a.lang)
        if not text:
            st["misses"][path] = now()
            cnt["miss"] += 1
            continue
        print(f"NEW     {artist} - {title}  match={e.get('match')} -> {rel}")
        write_lrc(dst, text, a.dry_run)
        wrote.append(rel)
        st["songs"][path] = {"key": e["key"], "rev": lyr[e["key"]]["rev"]}
        st["misses"].pop(path, None)
        cnt["new"] += 1

    # Navidrome에서 사라진 곡의 상태는 정리한다(.lrc는 곡 파일 옆에 남아 있어도 무해하므로 지우지 않는다).
    if not a.paths:
        for p in [p for p in st["songs"] if p not in in_nd]:
            st["songs"].pop(p)
        for p in [p for p in st["misses"] if p not in in_nd]:
            st["misses"].pop(p)

    rc = 0
    if not a.dry_run:
        rc = ensure_visible(wrote, st, restart=not a.no_restart)

    if not a.dry_run and not a.paths:
        st["seen"] = {k: v["rev"] for k, v in lyr.items()}
        if full_retry:
            st["full_retry"] = now()
    if not a.dry_run:
        save_state(st)
    print(cnt, file=sys.stderr)
    return rc


if __name__ == "__main__":
    sys.exit(main())
