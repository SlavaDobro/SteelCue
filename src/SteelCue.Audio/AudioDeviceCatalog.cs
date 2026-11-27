using NAudio.CoreAudioApi;
using SteelCue.Core.Audio;
using SteelCue.Core.Diagnostics;

namespace SteelCue.Audio;

public sealed class AudioDeviceCatalog : IAudioDeviceCatalog
{
    public IReadOnlyList<AudioDeviceInfo> GetOutputDevices() => Enumerate(DataFlow.Render, Role.Multimedia);

    public IReadOnlyList<AudioDeviceInfo> GetInputDevices() => Enumerate(DataFlow.Capture, Role.Communications);

    private static IReadOnlyList<AudioDeviceInfo> Enumerate(DataFlow flow, Role role)
    {
        // COM-объекты Core Audio создаём вне STA-потока интерфейса.
        return Task.Run<IReadOnlyList<AudioDeviceInfo>>(() =>
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                string? defaultId = null;
                if (enumerator.HasDefaultAudioEndpoint(flow, role))
                {
                    using var defaultDevice = enumerator.GetDefaultAudioEndpoint(flow, role);
                    defaultId = defaultDevice.ID;
                }

                var result = new List<AudioDeviceInfo>();
                foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
                {
                    using (device)
                    {
                        result.Add(new AudioDeviceInfo(device.ID, device.FriendlyName, device.ID == defaultId));
                    }
                }

                return result;
            }
            catch (Exception ex)
            {
                Diag.Error("Audio", "Не удалось получить список устройств.", ex);
                return [];
            }
        }).GetAwaiter().GetResult();
    }
}
