# Navidrome 음원 스택 운영 (oracle-a1)

Oracle 서버(`oracle-a1`)에서 Navidrome가 음원을 읽는 경로와 그 주변 자동화를 정리한 문서다.
가사 `.lrc` 동기화는 [`../navidrome-lrc`](../navidrome-lrc/export_lrc.py)에 따로 있다.

## 구성

```
Cloudflare R2  amator-navidrome/music
      │  rclone mount2  (music-mount.service)
      ▼
/srv/music  ──(bind, 읽기 전용)──▶  navidrome 컨테이너 /music
```

- **경로 규칙**: 스토리지 종류(b2, r2)를 이름에 넣지 않는다. 음원은 어디서든 `/srv/music`, 마운트 유닛은 `music-mount.service`.
  다른 스토리지로 옮길 때는 `music-mount.service`의 `ExecStart` 원격(`r2:amator-navidrome/music`)만 바꾼다.
  compose, 동기화, 백업, 검토 페이지는 건드리지 않는다.
- **마운트 루트를 붙인다**: rclone이 `music/` 접두어를 마운트 루트로 직접 마운트하고, 컨테이너는 그 루트를 붙잡는다.
  예전에는 마운트의 하위 폴더(`/srv/b2/music`)를 붙였는데, 그 폴더 항목이 교체되면 컨테이너만 옛 폴더(`/music//deleted`)에
  갇혀 R2의 새 파일·삭제를 보지 못했다(12/18~12/21에 5회 이상, 길게는 약 6시간).
- 같은 버킷에 `music/` 외 다른 접두어를 두어도 된다. 마운트에는 보이지 않는다. 다만 그 서비스가 `music/` 아래를 건드리지 않아야 한다.
- 경로를 바꿀 때는 `systemctl stop`으로 마운트를 내리면 `ExecStop`이 컨테이너를 멈춘다. 새 마운트가 붙으면 `ExecStartPost`가 컨테이너를 재시작한다.

## 이 디렉터리의 파일

| 파일 | 서버 위치 | 역할 |
|---|---|---|
| `music-mount.service` | `/etc/systemd/system/` | R2를 `/srv/music`에 마운트 |
| `navidrome-mount-guard` | `/usr/local/sbin/` | 컨테이너 `/music` 마운트가 낡았는지(`deleted`) 보고, 낡았으면 Navidrome 재시작 |
| `navidrome-mount-guard.service`, `.timer` | `/etc/systemd/system/` | 위 점검을 1분마다 실행 |
| `music-intake` | `/usr/local/sbin/` | 인박스 수집·태그 보정·중복 목록(`dupes`)·감사 등 CLI (아래 참조) |
| `music-intake.service`, `.timer` | `/etc/systemd/system/` | `intake`를 10분마다 실행 |
| `music-review` | `/usr/local/sbin/` | 중복곡 검토 등 관리 웹 페이지(`127.0.0.1:8099`) |
| `music-review.service` | `/etc/systemd/system/` | 위 페이지를 상시 실행 |

배포: 파일을 위 위치에 복사한 뒤 `systemctl daemon-reload && systemctl enable --now navidrome-mount-guard.timer`.
감시 스크립트는 재시작을 10분에 한 번 이하로 제한하고, 재시작 직전에 호스트·컨테이너 inode, 항목 수, 최근 프로세스를
`journalctl -u navidrome-mount-guard`에 남긴다.

```sh
journalctl -u navidrome-mount-guard | grep STALE   # 낡은 마운트가 다시 생겼는지
```

마운트 루트 방식으로 바꾼 뒤 `STALE`이 더 나오지 않으면 해결된 것으로 본다. (원인을 정확히 특정하지는 못했다.
동기화 쓰기, rclone 오류, 크론은 원인이 아님을 확인했다.)

## 스캔과 삭제 정책

`/srv/navidrome/docker-compose.yml`의 환경 변수:

```yaml
ND_SCANNER_SCHEDULE: 24h            # 주기 스캔(변경분). 컨테이너 시작 시각 기준
ND_SCANNER_PURGEMISSING: full       # 풀스캔 때만 없어진 곡 기록을 지운다
```

| 스캔 | 시간 | R2에서 읽는 양 | 없어진 곡 기록 |
|---|---|---|---|
| 변경분 (`navidrome scan`) | 약 25초~1분 30초 | 바뀐 폴더 | `missing` 표시만 |
| 풀스캔 (`navidrome scan -f`, 웹의 전체 스캔) | 8~11분 | **파일 전체, 약 16GB** (라이브러리와 같은 크기) | 지움 |

- R2는 외부 전송(egress) 요금이 없다. 과금되는 건 저장 용량과 요청 횟수다. 풀스캔을 자주 돌릴 이유는 없다.
- `PURGEMISSING=always`로 두지 않는 이유: R2 마운트가 순간적으로 비어 보일 때 변경분 스캔마다 곡 기록(좋아요·재생 횟수)이
  지워질 기회가 생긴다.
- 대신 중복 정리 페이지(`music-review`)가 휴지통 이동 직후 스캔 **한 번에만** `ND_SCANNER_PURGEMISSING=always`를 덮어쓴다
  (`docker exec -e ...`). 컨테이너가 보는 `/music` 항목 수가 호스트의 98% 이상일 때만 켜고, 아니면 평소 스캔만 한다.
  격리 환경 시험에서 곡 행, 좋아요, 빈 앨범이 함께 정리되고 고아 기록이 남지 않음을 확인했다.
- 회색 곡(스마트 플레이리스트의 `missing` 곡)이 남아 있으면 풀스캔을 한 번 돌리면 정리된다.

## 수집·검토 스크립트

서버에서 실제로 도는 파일을 그대로 저장소에 둔다. 서버를 고치면 이 사본도 같이 고친다(서버 파일과 바이트 단위로 같게 유지).
서버에서 바꾸기 전에는 백업(`*.bak-<날짜>-<이유>`)을 만든다. 비밀값은 코드에 없고 `/etc/music-intake.env`
(`ACOUSTID_KEY`, `NAVIDROME_USER`, `NAVIDROME_PASS`, 선택으로 Spotify 키)에서 읽는다. 이 파일은 저장소에 넣지 않는다.

- `music-intake` (`music-intake.timer`, 10분마다): 인박스 → `/srv/music` 이동, 태그·BPM·커버·ReplayGain,
  `dupes`(중복 목록 다시 만들기, 태그 캐시 `dup-tags.json`, `--full`로 캐시 무시), `audit`, `relabel` 등.
  중복 판정은 같은 MusicBrainz trackid 또는 같은 제목+아티스트(길이 무관, 사람이 검토).
- `music-review` (`127.0.0.1:8099`, Caddy 기본 인증 뒤의 `/admin/*`): 중복곡 검토, 플레이리스트 편집, suspect, 휴지통 이동.
  휴지통은 `/srv/inbox/trash/<시각>/`이며 비울 때까지 삭제가 아니다. 이동 직후 위의 "한 번만 `always`" 스캔이 돈다.
- 두 스크립트는 `/home/ubuntu/bpm-venv/bin/python`(BPM 분석 라이브러리가 든 가상환경)으로 실행한다. 이 가상환경은 저장소에 없다.
- 전환 직전 서버 파일 원본: `/home/ubuntu/mount-migration-20261221/` (롤백용).

## 롤백(마운트 전환을 되돌릴 때)

1. `systemctl stop music-mount.service`, `rmdir /srv/music`, `ln -s /srv/b2/music /srv/music`
2. 위 백업 디렉터리의 옛 유닛·스크립트·compose를 복원하고 `b2-music.service`를 다시 enable.

## 알려진 사항

- BusyBox(컨테이너)의 `ls`에는 `-f`가 없고, 정렬 때문에 3천 개 항목에 6초가 걸린다. 항목 수는 `find /music -maxdepth 1 | wc -l`로 센다(자기 자신 포함 +1).
- `music-backup`(restic → Google Drive)은 Drive 용량 초과(`storageQuotaExceeded`)로 12/19부터 실패했고 현재 타이머를 꺼 둔 상태다.
