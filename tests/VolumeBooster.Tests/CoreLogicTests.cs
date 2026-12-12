using NAudio.Wave;
using VolumeBooster.Core;
using VolumeBooster.Core.Audio;
using VolumeBooster.Core.Interop;

namespace VolumeBooster.Tests;

public class GainTests
{
    [Theory]
    [InlineData(100, 1f)]
    [InlineData(150, 1.5f)]
    [InlineData(400, 4f)]
    [InlineData(999, 4f)]
    [InlineData(-5, 0f)]
    public void Percent_maps_to_linear_amplitude(int percent, float expected) =>
        Assert.Equal(expected, Gain.ToLinear(percent), 3);

    [Fact]
    public void Four_hundred_percent_is_about_twelve_decibels() =>
        Assert.Equal(12.04, Gain.ToDecibels(400), 2);
}

public class LimiterTests
{
    [Fact]
    public void Quiet_signal_passes_unchanged()
    {
        var limiter = new Limiter(2, 48000);
        var buffer = Sine(0.5f, 4800);
        var original = (float[])buffer.Clone();

        limiter.Process(buffer, 0, buffer.Length);

        Assert.Equal(original, buffer);
    }

    [Fact]
    public void Boosted_signal_never_exceeds_ceiling()
    {
        var limiter = new Limiter(2, 48000, ceiling: 0.95f);
        var buffer = Sine(4f, 48000);

        limiter.Process(buffer, 0, buffer.Length);

        Assert.All(buffer, s => Assert.InRange(Math.Abs(s), 0, 0.95f + 1e-6f));
        Assert.True(buffer.Max() > 0.9f, "limited signal should stay near the ceiling, not be crushed");
    }

    [Fact]
    public void Gain_recovers_after_a_loud_burst()
    {
        var limiter = new Limiter(2, 48000, releaseMilliseconds: 50);
        var loud = Sine(3f, 4800);
        limiter.Process(loud, 0, loud.Length);
        Assert.True(limiter.Envelope < 0.5f);

        var quiet = Sine(0.1f, 48000);
        limiter.Process(quiet, 0, quiet.Length);

        Assert.True(limiter.Envelope > 0.99f);
    }

    private static float[] Sine(float amplitude, int frames)
    {
        var buffer = new float[frames * 2];
        for (int i = 0; i < frames; i++)
        {
            float v = amplitude * MathF.Sin(2 * MathF.PI * 440 * i / 48000f);
            buffer[2 * i] = v;
            buffer[2 * i + 1] = v;
        }
        return buffer;
    }
}

public class BoostPlannerTests
{
    [Fact]
    public void Untouched_app_is_left_alone() =>
        Assert.Null(BoostPlanner.EffectivePercent(new BoostSettings(), "chrome"));

    [Fact]
    public void Enabled_app_uses_its_own_percent()
    {
        var settings = new BoostSettings();
        settings.Apps["chrome"] = new AppBoost { Enabled = true, Percent = 250 };

        Assert.Equal(250, BoostPlanner.EffectivePercent(settings, "CHROME"));
    }

    [Fact]
    public void All_apps_mode_covers_apps_without_their_own_boost()
    {
        var settings = new BoostSettings { BoostAllApps = true, AllAppsPercent = 300 };
        settings.Apps["chrome"] = new AppBoost { Enabled = false, Percent = 120 };
        settings.Apps["vlc"] = new AppBoost { Enabled = true, Percent = 400 };

        Assert.Equal(300, BoostPlanner.EffectivePercent(settings, "chrome"));
        Assert.Equal(300, BoostPlanner.EffectivePercent(settings, "discord"));
        Assert.Equal(400, BoostPlanner.EffectivePercent(settings, "vlc"));
    }
}

public class SinkSelectorTests
{
    private static readonly DeviceInfo Speakers = new("{spk}", "스피커(Realtek(R) Audio)");
    private static readonly DeviceInfo Hdmi = new("{hdmi}", "LG ULTRAGEAR(NVIDIA High Definition Audio)");
    private static readonly DeviceInfo Digital = new("{spdif}", "Realtek Digital Output(Realtek(R) Audio)");

    [Fact]
    public void Prefers_digital_output_and_never_the_real_output() =>
        Assert.Equal(Digital, SinkSelector.Choose([Speakers, Hdmi, Digital], Speakers.Id, null));

    [Fact]
    public void Uses_the_users_choice_when_available() =>
        Assert.Equal(Hdmi, SinkSelector.Choose([Speakers, Hdmi, Digital], Speakers.Id, Hdmi.Id));

    [Fact]
    public void Ignores_a_choice_that_is_now_the_real_output() =>
        Assert.Equal(Digital, SinkSelector.Choose([Speakers, Hdmi, Digital], Hdmi.Id, Hdmi.Id));

    [Fact]
    public void Returns_null_with_a_single_device() =>
        Assert.Null(SinkSelector.Choose([Speakers], Speakers.Id, null));
}

public class AudioPolicyFormatTests
{
    private const string DeviceId = "{0.0.0.00000000}.{34951917-714a-4206-b699-ecbf4a7aa5c9}";

    [Fact]
    public void Formats_device_id_like_windows_stores_it() =>
        Assert.Equal(
            @"\\?\SWD#MMDEVAPI#{0.0.0.00000000}.{34951917-714a-4206-b699-ecbf4a7aa5c9}#{e6327cad-dcec-4949-ae8a-991e976a79d2}",
            AudioPolicy.ToPolicyId(DeviceId));

    [Fact]
    public void Recognises_routing_to_a_device()
    {
        Assert.True(AudioPolicy.IsRoutedTo(AudioPolicy.ToPolicyId(DeviceId), DeviceId));
        Assert.False(AudioPolicy.IsRoutedTo(null, DeviceId));
        Assert.False(AudioPolicy.IsRoutedTo(AudioPolicy.ToPolicyId("{0.0.0.00000000}.{other}"), DeviceId));
    }
}

public class SettingsStoreTests
{
    [Fact]
    public void Round_trips_and_normalises()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vb-test-{Guid.NewGuid():N}", "settings.json");
        var settings = new BoostSettings { BoostAllApps = true, AllAppsPercent = 999, SinkDeviceId = "{x}" };
        settings.Apps["Chrome"] = new AppBoost { Enabled = true, Percent = 250 };

        SettingsStore.Save(path, settings);
        var loaded = SettingsStore.Load(path);

        Assert.True(loaded.BoostAllApps);
        Assert.Equal(400, loaded.AllAppsPercent);
        Assert.Equal("{x}", loaded.SinkDeviceId);
        Assert.Equal(250, loaded.Apps["chrome"].Percent);
        Assert.True(loaded.Apps["CHROME"].Enabled);
        Directory.Delete(Path.GetDirectoryName(path)!, true);
    }

    [Fact]
    public void Corrupt_file_falls_back_to_defaults()
    {
        var path = Path.GetTempFileName();
        File.WriteAllText(path, "{ not json");

        Assert.False(SettingsStore.Load(path).BoostAllApps);
        File.Delete(path);
    }
}

public class RoutedLedgerTests
{
    [Fact]
    public void Persists_routed_apps_across_runs()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vb-ledger-{Guid.NewGuid():N}.json");
        var ledger = new RoutedLedger(path);
        ledger.Add("chrome");
        ledger.Add("vlc");
        ledger.Remove("vlc");

        var reloaded = new RoutedLedger(path);

        Assert.True(reloaded.Contains("CHROME"));
        Assert.False(reloaded.Contains("vlc"));
        File.Delete(path);
    }

    [Fact]
    public void Persists_the_spare_devices_original_mute_until_cleared()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vb-ledger-{Guid.NewGuid():N}.json");
        new RoutedLedger(path).SetMutedSink(new SinkMuteRecord("{spdif}", OriginalMute: false));

        var afterCrash = new RoutedLedger(path);
        Assert.Equal(new SinkMuteRecord("{spdif}", false), afterCrash.MutedSink);

        afterCrash.SetMutedSink(null);
        Assert.Null(new RoutedLedger(path).MutedSink);
        File.Delete(path);
    }

    [Fact]
    public void Remembers_spare_devices_while_any_app_is_listed()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vb-ledger-{Guid.NewGuid():N}.json");
        var ledger = new RoutedLedger(path);
        ledger.AddSink("{spdif}");
        ledger.Add("discord");
        ledger.Add("chrome");
        ledger.Remove("chrome");

        var reloaded = new RoutedLedger(path);
        Assert.Equal(["discord"], reloaded.Apps);
        Assert.Equal(["{spdif}"], reloaded.Sinks);

        reloaded.Remove("discord");
        Assert.Empty(new RoutedLedger(path).Sinks);
        File.Delete(path);
    }
}

public class PersistedRoutingTests
{
    private const string Spdif = "{0.0.0.00000000}.{spdif-1111}";
    private const string Headphones = "{0.0.0.00000000}.{phones-2222}";

    [Fact]
    public void Clears_only_listed_apps_parked_on_the_spare_device()
    {
        string root = $@"Software\VolumeBooster.Tests\{Guid.NewGuid():N}";
        try
        {
            using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(root))
            {
                Entry(key, "a_0", @"\Device\HarddiskVolume3\Apps\Discord.exe", AudioPolicy.ToPolicyId(Spdif));
                Entry(key, "b_0", @"\Device\HarddiskVolume3\Apps\vlc.exe", AudioPolicy.ToPolicyId(Headphones)); // user's own choice
                Entry(key, "c_0", @"\Device\HarddiskVolume3\Apps\Spotify.exe", AudioPolicy.ToPolicyId(Spdif));  // not ours
            }

            var cleared = PersistedRouting.ClearParked(["discord", "vlc"], [Spdif], root);

            Assert.Equal(["discord"], cleared);
            using var check = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(root)!;
            Assert.Equal([""], check.OpenSubKey("a_0")!.GetValueNames());
            Assert.Equal(AudioPolicy.ToPolicyId(Headphones), check.OpenSubKey("b_0")!.GetValue("001_000"));
            Assert.Equal(AudioPolicy.ToPolicyId(Spdif), check.OpenSubKey("c_0")!.GetValue("001_000"));
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(root, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void Missing_root_is_not_an_error() =>
        Assert.Empty(PersistedRouting.ClearParked(["discord"], [Spdif], $@"Software\VolumeBooster.Tests\{Guid.NewGuid():N}"));

    private static void Entry(Microsoft.Win32.RegistryKey root, string name, string exe, string device)
    {
        using var key = root.CreateSubKey(name);
        key.SetValue("", exe);
        foreach (var slot in new[] { "000_000", "001_000" })
        {
            key.SetValue(slot, device);
            key.SetValue(slot + "_p", "{96AD2960-B040-477C-B9F1-50C1DDCD2D72}");
        }
    }
}

public class BoostMixerTests
{
    private sealed class FakeSource(WaveFormat format, float gain) : IBoostSource
    {
        public BufferedWaveProvider Buffer { get; } = new(format, TimeSpan.FromSeconds(2)) { ReadFully = false };
        public float TargetGain { get; set; } = gain;

        public void Write(float value, int frames)
        {
            var floats = Enumerable.Repeat(value, frames * 2).ToArray();
            var bytes = new byte[floats.Length * 4];
            System.Buffer.BlockCopy(floats, 0, bytes, 0, bytes.Length);
            Buffer.AddSamples(bytes, 0, bytes.Length);
        }
    }

    [Fact]
    public void Applies_each_sources_gain_and_sums()
    {
        var mixer = new BoostMixer(48000);
        var a = new FakeSource(mixer.WaveFormat, 2f);
        var b = new FakeSource(mixer.WaveFormat, 1f);
        mixer.Add(a);
        mixer.Add(b);
        a.Write(0.1f, 2000);
        b.Write(0.1f, 2000);

        var output = new float[960];
        mixer.Read(output, 0, output.Length);

        Assert.All(output, s => Assert.Equal(0.3f, s, 4));
    }

    [Fact]
    public void Holds_back_until_the_jitter_buffer_is_primed()
    {
        var mixer = new BoostMixer(48000, prebufferMs: 30);
        var a = new FakeSource(mixer.WaveFormat, 1f);
        mixer.Add(a);
        a.Write(0.2f, 100); // ~2 ms, less than the 30 ms prebuffer

        var output = new float[200];
        mixer.Read(output, 0, output.Length);

        Assert.All(output, s => Assert.Equal(0f, s));
        Assert.Equal(100 * 8, a.Buffer.BufferedBytes);
    }

    [Fact]
    public void Underrun_plays_what_is_left_then_reprimes()
    {
        var mixer = new BoostMixer(48000, prebufferMs: 30);
        var a = new FakeSource(mixer.WaveFormat, 1f);
        mixer.Add(a);
        a.Write(0.2f, 1500);

        var primed = new float[2800]; // 1400 frames, leaves 100
        mixer.Read(primed, 0, primed.Length);
        Assert.All(primed, s => Assert.Equal(0.2f, s, 4));

        var output = new float[400]; // wants 200 frames, only 100 left
        mixer.Read(output, 0, output.Length);

        Assert.Equal(0.2f, output[199], 4);
        Assert.Equal(0f, output[200]);
        Assert.Equal(1, mixer.Underruns);

        a.Write(0.2f, 100);
        var next = new float[200];
        mixer.Read(next, 0, next.Length);
        Assert.All(next, s => Assert.Equal(0f, s));
    }

    [Fact]
    public void Each_underrun_grows_the_prebuffer_up_to_a_cap()
    {
        var mixer = new BoostMixer(48000, prebufferMs: 15);
        var a = new FakeSource(mixer.WaveFormat, 1f);
        mixer.Add(a);
        PlayOneSecond(mixer, a); // past the start-up window

        for (int i = 0; i < 10; i++)
        {
            a.Write(0.1f, 48 * 60);            // 60 ms: enough to prime at any prebuffer size
            mixer.Read(new float[96 * 60], 0, 96 * 60);   // drain it
            mixer.Read(new float[96 * 10], 0, 96 * 10);   // ask for 10 ms more: underrun
        }

        Assert.Equal([BoostMixer.MaxPrebufferMs], mixer.PrebufferMs);
        Assert.True(mixer.Underruns >= 5);
    }

    [Fact]
    public void Underrun_right_after_start_does_not_grow_the_prebuffer()
    {
        var mixer = new BoostMixer(48000, prebufferMs: 15);
        var a = new FakeSource(mixer.WaveFormat, 1f);
        mixer.Add(a);
        a.Write(0.1f, 48 * 20);
        mixer.Read(new float[96 * 20], 0, 96 * 20);
        mixer.Read(new float[96 * 10], 0, 96 * 10); // underrun within the first second

        Assert.Equal(1, mixer.Underruns);
        Assert.Equal([15], mixer.PrebufferMs);
    }

    private static void PlayOneSecond(BoostMixer mixer, FakeSource source)
    {
        for (int i = 0; i < 50; i++)
        {
            source.Write(0.1f, 48 * 20);
            mixer.Read(new float[96 * 20], 0, 96 * 20);
        }
    }

    [Fact]
    public void Starts_at_the_configured_prebuffer() =>
        Assert.Equal([15], WithSource(new BoostMixer(48000, prebufferMs: 15)).PrebufferMs);

    private static BoostMixer WithSource(BoostMixer mixer)
    {
        mixer.Add(new FakeSource(mixer.WaveFormat, 1f));
        return mixer;
    }

    [Fact]
    public void Trims_backlog_to_keep_latency_bounded()
    {
        var mixer = new BoostMixer(48000, maxBacklogMs: 150, trimToMs: 50);
        var a = new FakeSource(mixer.WaveFormat, 1f);
        mixer.Add(a);
        a.Write(0.1f, 48000 / 2); // 500 ms queued

        mixer.Read(new float[96], 0, 96);

        Assert.InRange(a.Buffer.BufferedDuration.TotalMilliseconds, 40, 55);
    }

    [Fact]
    public void Removed_source_is_no_longer_mixed()
    {
        var mixer = new BoostMixer(48000);
        var a = new FakeSource(mixer.WaveFormat, 1f);
        mixer.Add(a);
        mixer.Remove(a);
        a.Write(0.5f, 100);

        var output = new float[200];
        mixer.Read(output, 0, output.Length);

        Assert.All(output, s => Assert.Equal(0f, s));
    }
}

public class ConsoleRoutingTests
{
    [Fact]
    public void Console_never_parks_audio_on_a_virtual_microphone_or_an_unselected_output()
    {
        DeviceInfo speakers = new("local", "Main L/R");
        DeviceInfo cable = new("virtual", "CABLE Input (VB-Audio Virtual Cable)");
        DeviceInfo digital = new("spare", "Realtek Digital Output");
        DeviceInfo[] devices = [speakers, cable, digital];
        Assert.Equal(digital, ConsoleRouting.Choose(devices, speakers, null));
        Assert.Null(ConsoleRouting.Choose(devices, cable, digital.Id));
        Assert.Null(ConsoleRouting.Choose(devices, speakers, cable.Id));
        Assert.Null(ConsoleRouting.Choose([speakers, cable], speakers, digital.Id));
        Assert.Null(ConsoleRouting.Choose([speakers, new("a", "Headphones")], speakers, null));
    }
}

public class WindowsSupportTests
{
    [Theory]
    [InlineData(19041, false)]
    [InlineData(19045, false)]
    [InlineData(20347, false)]
    [InlineData(20348, true)]
    [InlineData(22000, true)]
    public void Process_loopback_requires_the_documented_build(int build, bool supported) =>
        Assert.Equal(supported, WindowsSupport.SupportsProcessLoopback(build));
}

public class RoutingCompatibilityTests
{
    [Fact]
    public void Interface_check_does_not_require_an_active_audio_session()
    {
        bool connected = false;
        Assert.Null(WindowsSupport.RoutingIssue(() => { connected = true; }));
        Assert.True(connected);
    }

    [Fact]
    public void Unavailable_private_interface_reports_an_actionable_error()
    {
        var error = WindowsSupport.RoutingIssue(() => throw new System.Runtime.InteropServices.COMException());
        Assert.Contains("볼륨 믹서", error);
    }
}
