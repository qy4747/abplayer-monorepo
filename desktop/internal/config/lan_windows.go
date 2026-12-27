package config

import (
	"unsafe"

	"golang.org/x/sys/windows"
)

// Windows adapter names survive DHCP renewal and changes to the display name.
func lanAdapters() map[int]lanAdapter {
	const flags = windows.GAA_FLAG_INCLUDE_GATEWAYS | windows.GAA_FLAG_SKIP_ANYCAST |
		windows.GAA_FLAG_SKIP_MULTICAST | windows.GAA_FLAG_SKIP_DNS_SERVER
	size := uint32(15 * 1024)
	for range 3 {
		buf := make([]byte, size)
		first := (*windows.IpAdapterAddresses)(unsafe.Pointer(&buf[0]))
		err := windows.GetAdaptersAddresses(windows.AF_INET, flags, 0, first, &size)
		if err == windows.ERROR_BUFFER_OVERFLOW && int(size) > len(buf) {
			continue
		}
		if err != nil {
			return nil
		}
		adapters := make(map[int]lanAdapter)
		for a := first; a != nil; a = a.Next {
			adapters[int(a.IfIndex)] = lanAdapter{
				id:          windows.BytePtrToString(a.AdapterName),
				description: windows.UTF16PtrToString(a.Description),
				gateway:     a.FirstGatewayAddress != nil,
			}
		}
		return adapters
	}
	return nil
}
