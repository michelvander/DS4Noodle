/*
DS4Windows
Copyright (C) 2023  Travis Nickles

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with this program.  If not, see <https://www.gnu.org/licenses/>.
*/

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace DS4Windows
{
    /// <summary>
    /// Records MouseAim pipeline samples for one guided trace run. Samples arrive on the
    /// output thread (~125 Hz), so the buffer is pre-allocated and guarded by a lock that is
    /// only held for a single array write.
    /// </summary>
    public sealed class MouseAimLabSession
    {
        // 60 s at 125 Hz with headroom; the lab only needs a few seconds per trace.
        private const int Capacity = 8192;

        private readonly object gate = new object();
        private readonly List<LabSample> samples = new List<LabSample>(Capacity);
        private bool recording;

        public LabTraceKind TraceKind { get; private set; }

        /// <summary>Guide path the session was recorded against (normalized -1..1).</summary>
        public IReadOnlyList<LabPoint> TracePath { get; private set; } = Array.Empty<LabPoint>();

        public bool IsRecording
        {
            get { lock (gate) return recording; }
        }

        public int Count
        {
            get { lock (gate) return samples.Count; }
        }

        /// <summary>Begin a run for the given trace. Any previous samples are discarded.</summary>
        public void Start(LabTraceKind kind, IReadOnlyList<LabPoint> tracePath)
        {
            lock (gate)
            {
                samples.Clear();
                TraceKind = kind;
                TracePath = tracePath ?? Array.Empty<LabPoint>();
                recording = true;
            }
        }

        public void Stop()
        {
            lock (gate) recording = false;
        }

        /// <summary>Drop the recording (used when the window is closed mid-run).</summary>
        public void Reset()
        {
            lock (gate)
            {
                recording = false;
                samples.Clear();
                TracePath = Array.Empty<LabPoint>();
            }
        }

        /// <summary>Pipeline tap. Cheap no-op while not recording or when full.</summary>
        public void Add(in LabSample sample)
        {
            lock (gate)
            {
                if (!recording || samples.Count >= Capacity) return;
                samples.Add(sample);
            }
        }

        /// <summary>Snapshot of the recorded samples, for drawing and metrics.</summary>
        public List<LabSample> Snapshot()
        {
            lock (gate) return new List<LabSample>(samples);
        }

        /// <summary>Latest sample without copying the whole buffer (live drawing).</summary>
        public bool TryPeekLast(out LabSample last)
        {
            lock (gate)
            {
                if (samples.Count == 0)
                {
                    last = default;
                    return false;
                }
                last = samples[samples.Count - 1];
                return true;
            }
        }

        /// <summary>
        /// Write the run to CSV inside the app data folder (Logs/mouseaim_lab_yyyyMMdd_HHmmss.csv).
        /// Returns the file path, or null when there was nothing to write or IO failed.
        /// </summary>
        public string ExportCsv()
        {
            List<LabSample> copy = Snapshot();
            if (copy.Count == 0) return null;

            try
            {
                string dir = Path.Combine(Global.appdatapath, "Logs");
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir,
                    $"mouseaim_lab_{DateTime.Now:yyyyMMdd_HHmmss}.csv");

                var sb = new StringBuilder(copy.Count * 48);
                sb.AppendLine("t,dx,dy,deflX,deflY,ax,ay");
                var ci = CultureInfo.InvariantCulture;
                for (int i = 0; i < copy.Count; i++)
                {
                    LabSample s = copy[i];
                    sb.Append(s.T.ToString("F4", ci)).Append(',')
                      .Append(s.Dx.ToString("F2", ci)).Append(',')
                      .Append(s.Dy.ToString("F2", ci)).Append(',')
                      .Append(s.DeflX.ToString("F4", ci)).Append(',')
                      .Append(s.DeflY.ToString("F4", ci)).Append(',')
                      .Append(s.Ax.ToString(ci)).Append(',')
                      .Append(s.Ay.ToString(ci)).AppendLine();
                }

                File.WriteAllText(file, sb.ToString());
                return file;
            }
            catch
            {
                // The lab must never crash the app for a diagnostic file.
                return null;
            }
        }
    }
}
