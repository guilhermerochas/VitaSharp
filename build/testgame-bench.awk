# Parser of build/testgame-bench.sh (POSIX awk: also the macOS awk and mawk). Three modes, by -v mode=:
#   pc     a VitaSharp.Desktop log of the test game's bench area: prints "metric<TAB>value" lines for the guest thread
#          -v thread=NAME (the end-of-run report: the thread's time-split, PERF phases, the HLE call counts, PERF
#          uniforms, PERF allocated), per bench frame (the frames the bench drew, presented or not).
#   phone  a phone's last.log or F8 log: the same metrics for -v thread=NAME from the periodic reports (medians).
#   table  A.tsv [B.tsv] [phone.tsv] (FS=tab, -v has_b=1 -v has_phone=1): the table the script prints.

function num(text) {
  gsub(/,/, ".", text)
  return text + 0
}

# The number right after the first match of the regular expression re (a string: a /re/ argument would be matched
# against $0 instead) in line.
function after(line, re,    rest) {
  if (!match(line, re)) {
    return ""
  }
  rest = substr(line, RSTART + RLENGTH)
  if (!match(rest, /^[0-9][0-9.,]*/)) {
    return ""
  }
  return num(substr(rest, RSTART, RLENGTH))
}

function emit(key, value) {
  if (value != "") {
    printf "%s\t%.4f\n", key, value
  }
}

# Median of values[1..count].
function median(values, count,    a, b, t) {
  for (a = 1; a <= count; a++) {
    for (b = a + 1; b <= count; b++) {
      if (values[b] < values[a]) {
        t = values[a]
        values[a] = values[b]
        values[b] = t
      }
    }
  }
  if (count == 0) {
    return ""
  }
  if (count % 2 == 1) {
    return values[(count + 1) / 2]
  }
  return (values[count / 2] + values[count / 2 + 1]) / 2
}

function add_sample(key, value) {
  if (value == "") {
    return
  }
  samples[key, ++sample_count[key]] = value
  if (!(key in sample_seen)) {
    sample_seen[key] = 1
    sample_order[++sample_keys] = key
  }
}

# --------------------------------------------------------------------------------------------- pc
mode == "pc" && /VSTEST bench config/ {
  bench_warmup = after($0, "warmup=")
  bench_present = after($0, "present=")
}
mode == "pc" && /VSTEST bench measured / {
  bench_frames = after($0, "measured ")
  bench_us = after($0, " frames in ")
}
mode == "pc" && /Process exit at guest frame / {
  presented = after($0, "guest frame ")
}
mode == "pc" && index($0, "  thread '" thread "' ") > 0 && /time-split=/ {
  split_line = $0
}
mode == "pc" && index($0, "PERF phases " thread ": ") > 0 {
  phase_cycles = after($0, "PERF phases [^:]*: ")
  phase_pacing = after($0, "pacing sleeps ")
}
mode == "pc" && /^\[[^]]*\] \[[^]]*\] \[[^]]*\] +[0-9]+ x [A-Za-z_]/ {
  rest = $0
  sub(/^\[[^]]*\] \[[^]]*\] \[[^]]*\] +/, "", rest)
  count = rest + 0
  sub(/^[0-9]+ x /, "", rest)
  sub(/ .*/, "", rest)
  hle_total += count
  hle_count[rest] = count
  hle_names[++hle_name_count] = rest
}
mode == "pc" && /PERF uniforms: / {
  uniform_kb = after($0, "copied by the guest ")
}
# the GC over the whole run (the test game's boot included), always there
mode == "pc" && /PERF allocated / {
  alloc_mb = after($0, "PERF allocated ")
  gc_count = after($0, "GC gen0 ") + after($0, " gen1 ") + after($0, " gen2 ")
  gc_pause = after($0, "GC pause total ")
}
# the GC over the measured frames: the desktop starts this window at its first 5 s frame-rate tick past
# VITASHARP_WORKER_PROF_FROM, so a short run may end before it (then only the whole run's numbers are printed)
mode == "pc" && /PERF gc window \(frames / {
  gc_line = $0
}

# GC numbers of a "PERF gc window" line, per drawn frame (present: drawn frames per presented frame).
function gc_metrics(line, present, sink,    first, last, frames) {
  first = after(line, "frames ")
  last = after(line, "frames [0-9]+-")
  frames = (last - first) * present
  if (frames <= 0) {
    return
  }
  sink["GC: KB allocated/frame"] = after(line, "s\\): ") / present
  sink["GC: collections per 1000 frames"] = (after(line, "gen0 \\+") + after(line, "gen1 \\+") \
    + after(line, "gen2 \\+")) * 1000 / frames
  sink["GC: pause % of the time"] = after(line, " ms \\(")
  sink["GC: longest pause in one frame ms"] = after(line, "longest pause in one frame ")
}
END {
  if (mode == "pc") {
    frames = bench_frames + bench_warmup
    if (frames <= 0) {
      print "testgame-bench: no 'VSTEST bench measured' line: the bench did not finish" > "/dev/stderr"
      exit 1
    }
    emit("wall ms/frame (measured frames, guest clock)", bench_us / 1000 / bench_frames)
    if (split_line != "") {
      code_ms = after(split_line, "time-split=\\[code [0-9]+ ")
      calls_ms = after(split_line, ", calls [0-9]+ ")
      waits_ms = after(split_line, ", waits [0-9]+ ")
      # the time-split's code part also holds the guest clock's pacing sleeps (PERF phases): taken out here
      code_ms -= phase_pacing
      emit("thread ms/frame: code+HLE+waits", (code_ms + calls_ms + waits_ms) / frames)
      emit("thread ms/frame: generated code (and dispatch)", code_ms / frames)
      emit("thread ms/frame: HLE calls (CPU and blocking)", calls_ms / frames)
      emit("thread ms/frame: waits", waits_ms / frames)
    } else {
      print "testgame-bench: no time-split line for thread " thread > "/dev/stderr"
    }
    if (phase_cycles != "") {
      emit("guest M cycles/frame", phase_cycles / frames)
      emit("ns per guest cycle (generated code)", code_ms / phase_cycles)
      emit("pacing sleeps ms/frame", phase_pacing / frames)
    }
    emit("HLE calls/frame (all)", hle_total / frames)
    for (i = 1; i <= hle_name_count && i <= 10; i++) {
      emit("calls/frame " hle_names[i], hle_count[hle_names[i]] / frames)
    }
    if (uniform_kb != "" && presented > 0) {
      emit("uniform KB/frame copied", uniform_kb * presented / frames)
    }
    if (gc_line != "") {
      gc_metrics(gc_line, bench_present > 0 ? bench_present : 1, gc)
      emit("GC: KB allocated/frame", gc["GC: KB allocated/frame"])
      emit("GC: collections per 1000 frames", gc["GC: collections per 1000 frames"])
      emit("GC: pause % of the time", gc["GC: pause % of the time"])
      emit("GC: longest pause in one frame ms", gc["GC: longest pause in one frame ms"])
    } else {
      print "testgame-bench: no 'PERF gc window' line (no 5 s tick between the warm-up and the end: more --frames)" \
        > "/dev/stderr"
    }
    if (alloc_mb != "") {
      emit("GC whole run: KB allocated/frame", alloc_mb * 1024 / frames)
      emit("GC whole run: collections", gc_count)
      emit("GC whole run: pause ms", gc_pause)
    }
  }
  if (mode == "phone") {
    for (k = 1; k <= sample_keys; k++) {
      key = sample_order[k]
      count = sample_count[key]
      for (i = 1; i <= count; i++) {
        values[i] = samples[key, i]
      }
      emit(key, median(values, count))
    }
  }
  if (mode == "table") {
    print_table()
  }
}

# --------------------------------------------------------------------------------------------- phone
mode == "phone" && index($0, "PERF cycles " thread " ") > 0 && /since the last report/ {
  guest = after($0, "guest code ")
  generated = after($0, "\\(generated code ")
  hle = after($0, "HLE calls from it ")
  add_sample("guest M cycles/frame", guest)
  add_sample("thread ms/frame: code+HLE+waits", after($0, "host time in native code "))
  add_sample("thread ms/frame: generated code (and dispatch)", generated)
  add_sample("thread ms/frame: HLE calls (CPU and blocking)", hle)
  if (guest > 0) {
    add_sample("ns per guest cycle (generated code)", generated / guest)
  }
}
mode == "phone" && /PERF thread window \(last / {
  span = after($0, "last ")
  shown = after($0, "s, ")
  if (shown > 0) {
    add_sample("wall ms/frame (measured frames, guest clock)", span * 1000 / shown)
  }
}
mode == "phone" && /PERF hle calls: / {
  total = 0
  rest = $0
  sub(/.*PERF hle calls: /, "", rest)
  while (match(rest, /[A-Za-z_0-9]+ [0-9]+ \([0-9.,]+\/frame\)/)) {
    item = substr(rest, RSTART, RLENGTH)
    rest = substr(rest, RSTART + RLENGTH)
    name = item
    sub(/ .*/, "", name)
    per = item
    sub(/.*\(/, "", per)
    sub(/\/frame\)/, "", per)
    total += num(per)
    add_sample("calls/frame " name, num(per))
  }
  add_sample("HLE calls/frame (top 12 listed)", total)
  add_sample("uniform KB/frame copied", after($0, "GXM uniforms copied "))
}
mode == "phone" && /PERF gc window \(frames / {
  delete phone_gc
  gc_metrics($0, 1, phone_gc)
  for (key in phone_gc) {
    add_sample(key, phone_gc[key])
  }
}

# --------------------------------------------------------------------------------------------- table
mode == "table" {
  if (FNR == 1) {
    file_index++
  }
  side = file_index == 1 ? "A" : (file_index == 2 && has_b ? "B" : "P")
  if (!($1 in table_seen)) {
    table_seen[$1] = 1
    table_order[++table_keys] = $1
  }
  table[side, $1] = $2
}

function cell(value) {
  if (value == "") {
    return "-"
  }
  return sprintf("%.2f", value)
}

function print_table(    k, key, a, b, p, line) {
  line = "metric\tPC A"
  if (has_b) {
    line = line "\tPC B\tB-A %"
  }
  if (has_phone) {
    line = line "\tphone\tphone/PC A"
  }
  print line
  for (k = 1; k <= table_keys; k++) {
    key = table_order[k]
    a = table["A", key]
    b = table["B", key]
    p = table["P", key]
    line = key "\t" cell(a)
    if (has_b) {
      line = line "\t" cell(b) "\t" ((a != "" && b != "" && a + 0 != 0) ? sprintf("%+.1f", (b - a) * 100 / a) : "-")
    }
    if (has_phone) {
      line = line "\t" cell(p) "\t" ((a != "" && p != "" && a + 0 != 0) ? sprintf("%.2f", p / a) : "-")
    }
    print line
  }
}
