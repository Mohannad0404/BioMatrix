using System;
using System.Collections.Generic;
using System.Linq;

namespace BioMetrixCore
{
	internal class ShiftDefinition
	{
		public TimeSpan ShiftStart { get; set; }
		public TimeSpan ShiftEnd { get; set; }
		public TimeSpan BreakStart { get; set; }
		public TimeSpan BreakEnd { get; set; }
		public TimeSpan OvertimeThreshold { get; set; } = TimeSpan.FromMinutes(15);
		public string Name { get; set; }
	}

	internal static class AttendanceClassifier
	{
		public static void ClassifyLogs(IEnumerable<MachineInfo> logs, ShiftDefinition shift)
		{
			if (logs == null || shift == null) return;

			// 1) De-duplicate near-simultaneous punches (within 90 seconds)
			var deduped = logs
				.Where(l => !string.IsNullOrWhiteSpace(l.DateTimeRecord))
				.Select(l => new { Info = l, When = DateTime.Parse(l.DateTimeRecord) })
				.OrderBy(x => x.Info.IndRegID).ThenBy(x => x.When)
				.ToList();
			for (int i = 1; i < deduped.Count; i++)
			{
				if (deduped[i].Info.IndRegID == deduped[i - 1].Info.IndRegID)
				{
					if ((deduped[i].When - deduped[i - 1].When) <= TimeSpan.FromSeconds(90))
					{
						// Mark current as duplicate and skip classification
						deduped[i].Info.IsFlagged = true;
						deduped[i].Info.Note = "Duplicate scan within 90s";
					}
				}
			}

			var grouped = deduped
				.GroupBy(x => new { x.Info.IndRegID, Date = x.When.Date })
				.ToList();

			foreach (var group in grouped)
			{
				var dayLogs = group
					.OrderBy(x => x.When)
					.Select(x => new { x.Info, x.When })
					.ToList();

				if (dayLogs.Count == 1)
				{
					AssignSingle(dayLogs[0].Info, dayLogs[0].When, shift);
					continue;
				}

				var firstWhen = dayLogs.First().When;
				var lastWhen = dayLogs.Last().When;
				var shiftStart = firstWhen.Date + shift.ShiftStart;
				var shiftEnd = firstWhen.Date + shift.ShiftEnd;

				// Segment: pre-shift, in-shift, post-shift
				var preShift = dayLogs.Where(x => x.When < shiftStart - shift.OvertimeThreshold && !x.Info.IsFlagged).ToList();
				var postShift = dayLogs.Where(x => x.When > shiftEnd + shift.OvertimeThreshold && !x.Info.IsFlagged).ToList();
				var inWindow = dayLogs.Where(x => x.When >= shiftStart - shift.OvertimeThreshold && x.When <= shiftEnd + shift.OvertimeThreshold && !x.Info.IsFlagged).ToList();

				// Pair overtime pre-shift: first = OvertimeIn, last before shift = OvertimeOut
				if (preShift.Count > 0)
				{
					preShift.First().Info.EventType = AttendanceEventType.OvertimeIn;
					if (preShift.Count > 1)
						preShift.Last().Info.EventType = AttendanceEventType.OvertimeOut;
				}

				// Pair overtime post-shift: first after shift = OvertimeIn, last of day = OvertimeOut
				if (postShift.Count > 0)
				{
					postShift.First().Info.EventType = AttendanceEventType.OvertimeIn;
					postShift.Last().Info.EventType = AttendanceEventType.OvertimeOut;
				}

				// In-shift punches: first = TimeIn, last = TimeOut, middles alternate BreakOut/BreakIn
				if (inWindow.Count > 0)
				{
					inWindow.First().Info.EventType = AttendanceEventType.TimeIn;
					if (inWindow.Count > 1)
						inWindow.Last().Info.EventType = AttendanceEventType.TimeOut;

					var middles = inWindow.Skip(1).Take(Math.Max(0, inWindow.Count - 2)).ToList();
					bool nextIsBreakOut = true;
					foreach (var mid in middles)
					{
						mid.Info.EventType = nextIsBreakOut ? AttendanceEventType.BreakOut : AttendanceEventType.BreakIn;
						nextIsBreakOut = !nextIsBreakOut;
					}
				}

				// Any unassigned entries set to Unknown and flag outliers
				foreach (var x in dayLogs.Where(x => x.Info.EventType == AttendanceEventType.Unknown))
				{
					x.Info.EventType = AttendanceEventType.Unknown;
					// Outliers: very early/late beyond 4 hours
					if (x.When < shiftStart - TimeSpan.FromHours(4) || x.When > shiftEnd + TimeSpan.FromHours(4))
					{
						x.Info.IsFlagged = true;
						x.Info.Note = "Unexpected scan time";
					}
				}
			}
		}

		private static void AssignSingle(MachineInfo info, DateTime when, ShiftDefinition shift)
		{
			var shiftStart = when.Date + shift.ShiftStart;
			var shiftEnd = when.Date + shift.ShiftEnd;
			if (when <= shiftStart + TimeSpan.FromMinutes(30))
			{
				info.EventType = AttendanceEventType.TimeIn;
			}
			else if (when >= shiftEnd - TimeSpan.FromMinutes(30))
			{
				info.EventType = AttendanceEventType.TimeOut;
			}
			else if (IsWithinBreakWindow(when, shift))
			{
				// Single punch during break window; assume BreakOut
				info.EventType = AttendanceEventType.BreakOut;
			}
			else
			{
				// Otherwise unknown/midday single punch: treat as TimeIn
				info.EventType = AttendanceEventType.TimeIn;
			}
    }

    // Remove AssignMiddle; handled by alternating logic

    private static bool IsWithinBreakWindow(DateTime when, ShiftDefinition shift)
		{
			var bs = when.Date + shift.BreakStart;
			var be = when.Date + shift.BreakEnd;
			return when >= bs && when <= be;
		}
}

internal static class AttendanceClassifier_Multi
{
    public static void ClassifyLogs(IEnumerable<MachineInfo> logs, IEnumerable<ShiftDefinition> shifts)
	{
		if (logs == null || shifts == null) return;
		var shiftList = shifts.ToList();
		if (shiftList.Count == 0)
			return;

		// De-duplicate as in single-shift logic
		var deduped = logs
			.Where(l => !string.IsNullOrWhiteSpace(l.DateTimeRecord))
			.Select(l => new { Info = l, When = DateTime.Parse(l.DateTimeRecord) })
			.OrderBy(x => x.Info.IndRegID).ThenBy(x => x.When)
			.ToList();
		for (int i = 1; i < deduped.Count; i++)
		{
			if (deduped[i].Info.IndRegID == deduped[i - 1].Info.IndRegID)
			{
				if ((deduped[i].When - deduped[i - 1].When) <= TimeSpan.FromSeconds(90))
				{
					deduped[i].Info.IsFlagged = true;
					deduped[i].Info.Note = "Duplicate scan within 90s";
				}
			}
		}

		// Group by user and date
		var grouped = deduped
			.GroupBy(x => new { x.Info.IndRegID, Date = x.When.Date })
			.ToList();

		foreach (var group in grouped)
		{
			var entries = group.OrderBy(x => x.When).ToList();
			// Allocate each punch to the best matching shift window (within OT extensions)
			var byShift = new Dictionary<ShiftDefinition, List<(MachineInfo Info, DateTime When)>>();
			foreach (var s in shiftList) byShift[s] = new List<(MachineInfo, DateTime)>();

			foreach (var e in entries)
			{
				ShiftDefinition best = null;
				TimeSpan bestDist = TimeSpan.MaxValue;
				foreach (var s in shiftList)
				{
					var start = e.When.Date + s.ShiftStart - s.OvertimeThreshold;
					var end = e.When.Date + s.ShiftEnd + s.OvertimeThreshold;
					if (e.When >= start && e.When <= end)
					{
						var dist = e.When < (e.When.Date + s.ShiftStart)
							? ((e.When.Date + s.ShiftStart) - e.When)
							: (e.When > (e.When.Date + s.ShiftEnd) ? (e.When - (e.When.Date + s.ShiftEnd)) : TimeSpan.Zero);
						if (dist < bestDist)
						{
							bestDist = dist;
							best = s;
						}
					}
				}
				if (best != null)
					byShift[best].Add((e.Info, e.When));
				else
				{
					e.Info.IsFlagged = true;
					e.Info.Note = "Outside all shift windows";
				}
			}

			// Classify within each shift window independently (supports multiple shifts/day)
			foreach (var kv in byShift)
			{
				var s = kv.Key;
				var list = kv.Value.OrderBy(x => x.When).ToList();
				if (list.Count == 0) continue;

				var shiftStart = list[0].When.Date + s.ShiftStart;
				var shiftEnd = list[0].When.Date + s.ShiftEnd;

				var pre = list.Where(x => x.When < shiftStart - s.OvertimeThreshold && !x.Info.IsFlagged).ToList();
				var post = list.Where(x => x.When > shiftEnd + s.OvertimeThreshold && !x.Info.IsFlagged).ToList();
				var inside = list.Where(x => x.When >= shiftStart - s.OvertimeThreshold && x.When <= shiftEnd + s.OvertimeThreshold && !x.Info.IsFlagged).ToList();

				if (pre.Count > 0)
				{
					pre.First().Info.EventType = AttendanceEventType.OvertimeIn;
					if (pre.Count > 1)
						pre.Last().Info.EventType = AttendanceEventType.OvertimeOut;
				}

				if (inside.Count > 0)
				{
					inside.First().Info.EventType = AttendanceEventType.TimeIn;
					if (inside.Count > 1)
						inside.Last().Info.EventType = AttendanceEventType.TimeOut;
					var mids = inside.Skip(1).Take(Math.Max(0, inside.Count - 2)).ToList();
					bool nextBreakOut = true;
					foreach (var m in mids)
					{
						m.Info.EventType = nextBreakOut ? AttendanceEventType.BreakOut : AttendanceEventType.BreakIn;
						nextBreakOut = !nextBreakOut;
					}
				}

				if (post.Count > 0)
				{
					post.First().Info.EventType = AttendanceEventType.OvertimeIn;
					post.Last().Info.EventType = AttendanceEventType.OvertimeOut;
				}
			}
        }
    }
}
}
