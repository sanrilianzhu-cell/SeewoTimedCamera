using System;
using System.Collections.Generic;
using System.Linq;

namespace SeewoTimedCamera
{
    public static class CameraSelectionPolicy
    {
        public static CameraDeviceInfo Select(
            IEnumerable<CameraDeviceInfo> devices,
            string configuredPath,
            string configuredName)
        {
            List<CameraDeviceInfo> available = devices == null
                ? new List<CameraDeviceInfo>()
                : devices.ToList();
            if (available.Count == 0)
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(configuredPath))
            {
                // A configured hardware path is authoritative. Never fall through
                // to another camera when it is absent.
                return available.FirstOrDefault(delegate(CameraDeviceInfo device)
                {
                    return string.Equals(
                        device.DevicePath,
                        configuredPath,
                        StringComparison.OrdinalIgnoreCase);
                });
            }

            if (!string.IsNullOrWhiteSpace(configuredName))
            {
                List<CameraDeviceInfo> matches = available
                    .Where(delegate(CameraDeviceInfo device)
                    {
                        return string.Equals(
                            device.Name,
                            configuredName,
                            StringComparison.OrdinalIgnoreCase);
                    })
                    .ToList();
                return matches.Count == 1 ? matches[0] : null;
            }

            // With no saved identity, only an unambiguous single camera is safe.
            return available.Count == 1 ? available[0] : null;
        }
    }
}
