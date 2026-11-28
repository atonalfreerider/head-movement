using System.Collections.Generic;
using System.IO;
using System.Text;
using NUnit.Framework;
using UnityEngine;

public class LibraryAndAudioTests
{
    [Test]
    public void WavLoader_Decodes16BitStereoPcmSampleExact()
    {
        string tmp = Path.Combine(Path.GetTempPath(), "hm_wavloader_test.wav");
        try
        {
            const int sampleRate = 48000;
            const ushort channels = 2;
            const int frames = 480;
            using (FileStream fs = new(tmp, FileMode.Create, FileAccess.Write))
            using (BinaryWriter bw = new(fs, Encoding.ASCII))
            {
                int dataBytes = frames * channels * 2;
                bw.Write(Encoding.ASCII.GetBytes("RIFF"));
                bw.Write(36 + dataBytes);
                bw.Write(Encoding.ASCII.GetBytes("WAVE"));
                bw.Write(Encoding.ASCII.GetBytes("fmt "));
                bw.Write(16);
                bw.Write((ushort)1); // PCM
                bw.Write(channels);
                bw.Write(sampleRate);
                bw.Write(sampleRate * channels * 2);
                bw.Write((ushort)(channels * 2));
                bw.Write((ushort)16);
                bw.Write(Encoding.ASCII.GetBytes("data"));
                bw.Write(dataBytes);
                for (int i = 0; i < frames; i++)
                {
                    short l = (short)(i == 0 ? 16384 : -8192);
                    short r = (short)(i == 0 ? -16384 : 8192);
                    bw.Write(l);
                    bw.Write(r);
                }
            }

            bool ok = WavLoader.TryLoad(tmp, out AudioClip clip, out string err);
            Assert.IsTrue(ok, $"WavLoader failed: {err}");
            Assert.IsNotNull(clip);
            Assert.AreEqual(sampleRate, clip.frequency);
            Assert.AreEqual(channels, clip.channels);
            Assert.AreEqual(frames, clip.samples);

            float[] samples = new float[4];
            clip.GetData(samples, 0);
            Assert.AreEqual(0.5f, samples[0], 1e-3f);
            Assert.AreEqual(-0.5f, samples[1], 1e-3f);
            Assert.AreEqual(-0.25f, samples[2], 1e-3f);
            Assert.AreEqual(0.25f, samples[3], 1e-3f);
            Object.DestroyImmediate(clip);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Test]
    public void LibraryData_FiltersAndSortsCoursesJackAndJillLevelsAndPerformances()
    {
        var films = new List<LibraryEntry>
        {
            new() { Id = "perf", Title = "Stage Show", Category = "performance" },
            new() { Id = "jnj_allstar", Title = "Heat Pro", Category = "jack_and_jill", Level = "All-Star" },
            new() { Id = "jnj_novice", Title = "Heat Novice", Category = "jack_and_jill", Level = "Novice" },
            new() { Id = "jnj_inter", Title = "Heat Inter", Category = "jack_and_jill", Level = "Intermediary" },
            new() { Id = "jnj_adv", Title = "Heat Adv", Category = "jack_and_jill", Level = "Advanced" },
            new() { Id = "c_princ", Title = "Principles", Category = "course", Course = "Counterbalance", CourseRole = "Principles", CourseOrder = 3 },
            new() { Id = "c_demo", Title = "Demo", Category = "course", Course = "Counterbalance", CourseRole = "Lesson Demo", CourseOrder = 2 },
            new() { Id = "c_recap", Title = "Recap", Category = "course", Course = "Counterbalance", CourseRole = "Class Recap", CourseOrder = 1 }
        };

        // All view: Courses (1->2->3), then Jack & Jill (Novice->Intermediate->Advanced->All-Star), then Performances
        var all = LibraryData.FilterAndSort(films, "all");
        Assert.AreEqual(8, all.Count);
        Assert.AreEqual("c_recap", all[0].Id);
        Assert.AreEqual("c_demo", all[1].Id);
        Assert.AreEqual("c_princ", all[2].Id);
        Assert.AreEqual("jnj_novice", all[3].Id);
        Assert.AreEqual("jnj_inter", all[4].Id);
        Assert.AreEqual("jnj_adv", all[5].Id);
        Assert.AreEqual("jnj_allstar", all[6].Id);
        Assert.AreEqual("perf", all[7].Id);

        // NormalizeLevel accepts "Intermediary" -> "Intermediate"
        var interOnly = LibraryData.FilterAndSort(films, "jack_and_jill", "Intermediate");
        Assert.AreEqual(1, interOnly.Count);
        Assert.AreEqual("jnj_inter", interOnly[0].Id);
        Assert.AreEqual("Jack & Jill · Intermediate", interOnly[0].BadgeText);

        var courses = LibraryData.FilterAndSort(films, "course");
        Assert.AreEqual(3, courses.Count);
        Assert.AreEqual("Course · Class Recap", courses[0].BadgeText);

        var perfs = LibraryData.FilterAndSort(films, "performance");
        Assert.AreEqual(1, perfs.Count);
        Assert.AreEqual("Performance", perfs[0].BadgeText);
    }
}
