"""Offline statistics for *actual*, strictly ordered, uniquely presented frames.

The producer is external to this parser. Q03 SurfaceFlinger collection is
separate; app-produced and layer-presented timestamps are distinct sources.
Do not feed it screenshot/refresh/canvas poll times.
"""
import argparse
import csv
import json
import math

SOURCES = ("app_produced", "surfaceflinger_layer_presented", "compositor_presented", "browser_canvas_updated")
INVALID_TS = (0, 9223372036854775807)  # SF empty / pending sentinels

def calculate(rows, start_ns, end_ns, target_fps):
    if start_ns < 0 or end_ns <= start_ns or target_fps <= 0:
        raise ValueError("Invalid window or target FPS")
    frames = []
    for value in rows:
        ts = int(value)
        if not 0 < ts < INVALID_TS[1]:
            raise ValueError("Invalid/pending timestamp")
        if frames and ts <= frames[-1]:
            raise ValueError("Frame sequence must be strictly ordered and deduplicated by producer")
        frames.append(ts)
    if any(ts < start_ns or ts >= end_ns for ts in frames):
        raise ValueError("Frames outside the half-open measurement window")
    results = {"count": len(frames), "duration_s":(end_ns-start_ns)/1e9,
               "fps": len(frames)*1e9/(end_ns-start_ns),
               "p50_ms":None,"p95_ms":None,"p99_ms":None,"one_percent_low_fps":None,
               "stall_count":None,"dropped_frames":None}
    intervals = sorted((b-a)/1e6 for a,b in zip(frames,frames[1:]))
    if intervals:
        for percentile in (50,95,99):
            results[f"p{percentile}_ms"]=intervals[math.ceil(len(intervals)*percentile/100)-1]
        slow = intervals[-math.ceil(len(intervals)/100):]
        results["one_percent_low_fps"]=1000/(sum(slow)/len(slow))
        results["stall_count"]=sum(i>max(100,3000/target_fps) for i in intervals)
    return results

def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("csv")
    p.add_argument("--source",choices=SOURCES,required=True)
    p.add_argument("--start-ns",type=int,required=True)
    p.add_argument("--end-ns",type=int,required=True)
    p.add_argument("--target-fps",type=int,required=True)
    a=p.parse_args()
    with open(a.csv,newline="") as f:
        values=[r["timestamp_ns"] for r in csv.DictReader(f)]
    print(json.dumps({"source":a.source,**calculate(values,a.start_ns,a.end_ns,a.target_fps)},indent=2))

if __name__=="__main__":
    main()
