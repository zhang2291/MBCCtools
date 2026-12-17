"""Conservative archive reconciliation for numbered, newest-first record pages."""
from collections import Counter, defaultdict
from itertools import groupby
import re
from datetime import datetime

if __package__:
    from .gacha_common import KNOWN_SINNERS, _normalize_name
else:
    from gacha_common import KNOWN_SINNERS, _normalize_name

TIERS = {"狂", "危", "普"}


def second(cells):
    if not cells:
        return None
    value = re.sub(r"^(\d{4}-\d{2}-\d{2})[.\s_T]*(\d{2}:)", r"\1 \2", str(cells[0]).strip())
    try:
        return datetime.strptime(value, "%Y-%m-%d %H:%M:%S").isoformat(sep=" ")
    except ValueError:
        return None


def _pool_key(value):
    return re.sub(r"[\s·・‧.．•●]+", "", value)


def fingerprint(row):
    """Do not use the current display label as the identity of a new-format row."""
    cells = row["cells"]
    raw = row.get("raw_ocr_text")
    return (_pool_key(cells[1]), _normalize_name(raw if raw is not None else cells[-1]), row.get("rarity"))


class Reconcile:
    def __init__(self, history, foreign=(), uncertain_foreign=(), *, original_rows=None, active_type=None, normalize_type=None):
        self.original_rows = history if original_rows is None else original_rows
        self.normalize_type = normalize_type or (lambda value: value)
        self.active_type = self.normalize_type(active_type)
        self.repairs = {}
        self.verified_name_repairs = set()
        self.history = defaultdict(list)
        for row in history:
            ts = second(row["cells"])
            if ts:
                self.history[ts].append(row)
        self.latest_history = max(self.history, default=None)
        self.oldest_history = min(self.history, default=None)
        self.newest = None
        self.oldest = None
        self.page = 0
        self.tail = []
        self.staged = []
        self.ambiguous = set()
        self.resolved_seconds = set()
        self.foreign = defaultdict(list)
        self.uncertain_foreign = defaultdict(list)
        self.foreign_ids = set()
        for rows, by_second in ((foreign, self.foreign), (uncertain_foreign, self.uncertain_foreign)):
            for row in rows:
                ts = second(row["cells"])
                if ts:
                    by_second[ts].append(row)
                    self.foreign_ids.add(id(row))
        self.known = 0
        self.boundary_matched = False
        self.anchor_seconds = 0
        self.anchor_rows = 0
        self.invalid = False

    def append(self, page, rows):
        if page == self.page and page:
            return False
        if page != self.page + 1 or not rows:
            self.invalid = True
            return False
        timeline = [second(r["cells"]) for r in self.tail + rows]
        if any(t is None for t in timeline) or timeline != sorted(timeline, reverse=True):
            self.invalid = True
            return False
        self.newest = self.newest or timeline[0]
        self.oldest = timeline[-1]
        self.page = page
        buckets = [list(g) for _, g in groupby(self.tail + rows, lambda r: second(r["cells"]))]
        self.tail = buckets.pop()
        for bucket in buckets:
            self._resolve(bucket)
        return True

    def finish(self):
        if self.tail and not self.invalid:
            self._resolve(self.tail)
            self.tail = []

    @staticmethod
    def _confirmed_name(row):
        tier = row.get("visual_rarity")
        name = _normalize_name(row["cells"][-1])
        raw = row.get("raw_ocr_text")
        return (name if tier in TIERS and tier == row.get("rarity")
                and row.get("name_unresolved") is False and isinstance(raw, str)
                and _normalize_name(raw) == name and KNOWN_SINNERS.get(name) == tier else None)

    @staticmethod
    def _verified_old_name(row):
        name = row.get("verified_repair_name")
        tier = row.get("visual_rarity")
        return (name if name and name == row["cells"][-1] and not row.get("name_unresolved")
                and tier in TIERS and tier == row.get("rarity") and KNOWN_SINNERS.get(name) == tier else None)

    def _locked_type(self, previous, candidate):
        return (bool(self.active_type)
                and self.normalize_type(previous.get("type")) == self.active_type
                and self.normalize_type(candidate.get("type")) == self.active_type)

    @staticmethod
    def _assignment(edges):
        """An augmenting-path matching; repeated equal rows are distinct slots."""
        owner = [-1] * len(edges)

        def augment(left, seen):
            for right in edges[left]:
                if right in seen:
                    continue
                seen.add(right)
                if owner[right] < 0 or augment(owner[right], seen):
                    owner[right] = left
                    return True
            return False

        for left in sorted(range(len(edges)), key=lambda i: len(edges[i])):
            if not augment(left, set()):
                return None
        assigned = [-1] * len(edges)
        for right, left in enumerate(owner):
            assigned[left] = right
        return owner, assigned

    @staticmethod
    def _possible_edges(edges, owner):
        """An edge can enter a perfect matching iff it closes an alternating cycle."""
        outgoing = [{owner[right] for right in options} for options in edges]
        reachable = []
        for start in range(len(edges)):
            seen, visit = {start}, [start]
            while visit:
                for other in outgoing[visit.pop()] - seen:
                    seen.add(other)
                    visit.append(other)
            reachable.append(seen)
        return [[r for r in options if left in reachable[owner[r]]]
                for left, options in enumerate(edges)]

    @staticmethod
    def _repair_payload(kind, row):
        if not kind:
            return None
        return (kind, row["cells"][-1], row.get("raw_ocr_text"), row.get("rarity"),
                row.get("visual_rarity"), row.get("name_unresolved"),
                row.get("name_needs_rescan"), row.get("type"))

    def _match_bucket(self, ts, old, current, *, foreign):
        if not old or len(old) != len(current):
            return False
        left_keys = [fingerprint(row) for row in old]
        right_keys = [fingerprint(row) for row in current]
        # The exceptional dense matching path is bounded. Large exact
        # multisets still dedup, but are too large to infer any repairs here.
        if len(old) > 64:
            if Counter(left_keys) != Counter(right_keys):
                return False
            self.known += len(current)
            if any(row.get("name_unresolved") or row.get("rarity") not in TIERS for row in old + current):
                self.ambiguous.add(ts)
            return True

        confirmed = [self._confirmed_name(row) for row in current]
        old_corrected = [self._verified_old_name(row) for row in old]
        edges = [dict() for _ in old]
        for i, previous in enumerate(old):
            for j, candidate in enumerate(current):
                before, after = left_keys[i], right_keys[j]
                if before == after:
                    if (previous.get("name_unresolved") and not candidate.get("name_unresolved")
                            and candidate.get("rarity") in TIERS):
                        edges[i][j] = "same"
                    else:
                        edges[i][j] = None
                elif before[:2] == after[:2] and before[2] not in TIERS and after[2] in TIERS:
                    edges[i][j] = "rarity"
                elif (before[0] == after[0] and before[2] == after[2] and old_corrected[i]
                      and old_corrected[i] == confirmed[j] and self._locked_type(previous, candidate)):
                    edges[i][j] = None

        match = self._assignment(edges)
        if match is None:
            # Permit only one disputed name per bucket. Every other old row
            # must be represented through exact, already verified evidence.
            pending = [i for i, row in enumerate(old) if row.get("name_unresolved") is True]
            if len(pending) != 1:
                return False
            i = pending[0]
            previous = old[i]
            tier = previous.get("visual_rarity")
            before = left_keys[i]
            if (id(previous) in self.foreign_ids or tier not in TIERS or tier != before[2]
                    or not isinstance(previous.get("raw_ocr_text"), str)
                    or (KNOWN_SINNERS.get(before[1]) == tier and not previous.get("name_needs_rescan"))):
                return False
            # Do not combine a disputed name inference with unrelated
            # rarity corrections, and require indistinguishable duplicates
            # to provide the same positive evidence.
            edges = [{j: kind for j, kind in choices.items() if kind != "rarity"} for choices in edges]
            payloads_by_key = defaultdict(set)
            for key, row in zip(right_keys, current):
                payloads_by_key[key].add(self._repair_payload("changed", row))
            for j, candidate in enumerate(current):
                after = right_keys[j]
                if (j not in edges[i] and before[0] == after[0] and before[2] == after[2]
                        and len(payloads_by_key[after]) == 1
                        and confirmed[j] and self._locked_type(previous, candidate)):
                    edges[i][j] = "changed"
            match = self._assignment(edges)
            if match is None:
                return False

        owner, assigned = match
        possible = self._possible_edges(edges, owner)
        repairs = {}
        ambiguous = False
        for i, options in enumerate(possible):
            payloads = {self._repair_payload(edges[i][j], current[j]) for j in options}
            if len(payloads) != 1:
                ambiguous = True
            elif next(iter(payloads)) is not None:
                if id(old[i]) in self.foreign_ids:
                    ambiguous = True
                else:
                    j = assigned[i]
                    repairs[id(old[i])] = (edges[i][j], current[j])
        self.known += len(current)
        if ambiguous:
            self.ambiguous.add(ts)
            return True
        for key, (kind, candidate) in repairs.items():
            self.repairs[key] = candidate
            if kind == "changed":
                self.verified_name_repairs.add(key)
        resolved = all(
            left.get("rarity") in TIERS or id(left) in repairs for left in old
        ) and all(
            current[j].get("rarity") in TIERS and (
                (not old[i].get("name_unresolved")
                 and (not current[j].get("name_unresolved") or old_corrected[i]))
                or (id(old[i]) in repairs and not current[j].get("name_unresolved"))
            )
            for i, options in enumerate(possible) for j in options
        )
        if resolved:
            self.resolved_seconds.add(ts)
            if not foreign and not repairs:
                if self.boundary_matched:
                    self.anchor_seconds += 1
                    self.anchor_rows += len(current)
                self.boundary_matched = True
        return True

    def _resolve(self, bucket):
        ts = second(bucket[0]["cells"])
        pools = {_pool_key(row["cells"][1]) for row in bucket}
        foreign = [r for r in self.foreign.get(ts, ()) if _pool_key(r["cells"][1]) in pools]
        unverified = [r for r in self.uncertain_foreign.get(ts, ()) if _pool_key(r["cells"][1]) in pools]
        old = self.history.get(ts, []) + foreign
        if unverified:
            # When the current heading is unknown, a typed import could belong
            # to another tracking type. Never guess which side owns the row.
            self.ambiguous.add(ts)
            self.boundary_matched = False
            self.anchor_seconds = self.anchor_rows = 0
            return
        if self._match_bucket(ts, old, bucket, foreign=foreign):
            if ts in self.resolved_seconds and not foreign and not any(id(row) in self.repairs for row in old):
                return
        elif old or (self.latest_history and self.oldest_history <= ts <= self.latest_history):
            # Missing identities or count conflicts could be real gaps. Do not
            # silently insert a guessed difference into an archived second.
            self.ambiguous.add(ts)
        else:
            self.staged.extend(bucket)
            if all(r.get("rarity") in TIERS and not r.get("name_unresolved") for r in bucket):
                self.resolved_seconds.add(ts)
        self.boundary_matched = False
        self.anchor_seconds = self.anchor_rows = 0

    @property
    def can_stop(self):
        return not self.invalid and not self.ambiguous and self.anchor_seconds >= 2 and self.anchor_rows >= 3


def display_name(row, normalize):
    if not row.get("name_unresolved"):
        return row["cells"][-1]
    raw = row.get("raw_ocr_text") or ""
    tier = row.get("visual_rarity")
    name = normalize(raw)
    if not row.get("name_needs_rescan") and tier in TIERS and KNOWN_SINNERS.get(name) == tier:
        return name
    return "名称待识别" if tier == "狂" else (raw or "名称待识别")
