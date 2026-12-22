// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// NAOT-LLVM: host name lookups on wasi:sockets/ip-name-lookup whose completion the managed event loop waits for.
// getaddrinfo of wasi-libc uses the same interface, but blocks until the lookup ends.

#include "pal_config.h"
#include "pal_dns_wasi.h"
#include "pal_utilities.h"

#include <string.h>

#if defined(__wasip2__)

#include <wasi/wasip2.h>

static int32_t ConvertLookupError(ip_name_lookup_error_code_t error)
{
    switch (error)
    {
        // The host rejects a string which cannot be a host name, such as "test.123". Elsewhere that is an unknown host.
        case NETWORK_ERROR_CODE_INVALID_ARGUMENT:
        case NETWORK_ERROR_CODE_NAME_UNRESOLVABLE:
            return GetAddrInfoErrorFlags_EAI_NONAME;
        case NETWORK_ERROR_CODE_TEMPORARY_RESOLVER_FAILURE:
            return GetAddrInfoErrorFlags_EAI_AGAIN;
        case NETWORK_ERROR_CODE_OUT_OF_MEMORY:
            return GetAddrInfoErrorFlags_EAI_MEMORY;
        default:
            return GetAddrInfoErrorFlags_EAI_FAIL;
    }
}

int32_t SystemNative_StartResolveAddresses(const uint8_t* name, int32_t nameLength, int32_t* stream)
{
    // The network is kept for the life of the process.
    static instance_network_own_network_t network;
    static bool initialized = false;
    if (!initialized)
    {
        network = instance_network_instance_network();
        initialized = true;
    }

    wasip2_string_t hostName = { (uint8_t*)name, (size_t)nameLength };
    ip_name_lookup_own_resolve_address_stream_t result;
    ip_name_lookup_error_code_t error;
    if (!ip_name_lookup_resolve_addresses(network_borrow_network(network), &hostName, &result, &error))
    {
        // Preview 1 has no lookup, see WasiPreview1.cpp.
        return error == NETWORK_ERROR_CODE_NOT_SUPPORTED ? -1 : ConvertLookupError(error);
    }

    *stream = result.__handle;
    return GetAddrInfoErrorFlags_EAI_SUCCESS;
}

int32_t SystemNative_ResolveNextAddress(int32_t stream, IPAddress* address, int32_t* state)
{
    ip_name_lookup_own_resolve_address_stream_t owned = { stream };
    ip_name_lookup_option_ip_address_t result;
    ip_name_lookup_error_code_t error;

    memset(address, 0, sizeof(*address));
    if (!ip_name_lookup_method_resolve_address_stream_resolve_next_address(
            ip_name_lookup_borrow_resolve_address_stream(owned), &result, &error))
    {
        if (error == NETWORK_ERROR_CODE_WOULD_BLOCK)
        {
            *state = ResolveAddressState_Pending;
            return GetAddrInfoErrorFlags_EAI_SUCCESS;
        }

        return ConvertLookupError(error);
    }

    if (!result.is_some)
    {
        *state = ResolveAddressState_End;
    }
    else if (result.val.tag == NETWORK_IP_ADDRESS_IPV4)
    {
        address->Address[0] = result.val.val.ipv4.f0;
        address->Address[1] = result.val.val.ipv4.f1;
        address->Address[2] = result.val.val.ipv4.f2;
        address->Address[3] = result.val.val.ipv4.f3;
        *state = ResolveAddressState_Address;
    }
    else
    {
        const uint16_t groups[8] =
        {
            result.val.val.ipv6.f0, result.val.val.ipv6.f1, result.val.val.ipv6.f2, result.val.val.ipv6.f3,
            result.val.val.ipv6.f4, result.val.val.ipv6.f5, result.val.val.ipv6.f6, result.val.val.ipv6.f7
        };
        for (int i = 0; i < 8; i++)
        {
            address->Address[2 * i] = (uint8_t)(groups[i] >> 8);
            address->Address[2 * i + 1] = (uint8_t)groups[i];
        }
        address->IsIPv6 = 1;
        *state = ResolveAddressState_Address;
    }

    return GetAddrInfoErrorFlags_EAI_SUCCESS;
}

int32_t SystemNative_SubscribeResolveAddresses(int32_t stream)
{
    ip_name_lookup_own_resolve_address_stream_t owned = { stream };
    return ip_name_lookup_method_resolve_address_stream_subscribe(ip_name_lookup_borrow_resolve_address_stream(owned)).__handle;
}

void SystemNative_DropResolveAddresses(int32_t stream)
{
    ip_name_lookup_own_resolve_address_stream_t owned = { stream };
    ip_name_lookup_resolve_address_stream_drop_own(owned);
}

#else // !__wasip2__

// The threaded runtime is built for preview 1, which has no lookup: the managed side falls back to getaddrinfo.
int32_t SystemNative_StartResolveAddresses(const uint8_t* name, int32_t nameLength, int32_t* stream)
{
    (void)name;
    (void)nameLength;
    (void)stream;
    return -1;
}

int32_t SystemNative_ResolveNextAddress(int32_t stream, IPAddress* address, int32_t* state)
{
    (void)stream;
    (void)address;
    (void)state;
    return GetAddrInfoErrorFlags_EAI_FAIL;
}

int32_t SystemNative_SubscribeResolveAddresses(int32_t stream)
{
    (void)stream;
    return -1;
}

void SystemNative_DropResolveAddresses(int32_t stream)
{
    (void)stream;
}

#endif // __wasip2__
