// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// TLS clients on Mbed TLS, for SslStream (SslStreamPal.MbedTls.cs), and the check of a chain of certificates, for
// X509Chain (ChainPal.MbedTls.cs). The bytes of a connection come from and go to the managed code, which has the socket.

#include "pal_compiler.h"
#include "pal_types.h"

#include <limits.h>
#include <pthread.h>
#include <stdlib.h>
#include <string.h>
#include <sys/time.h>

#include <mbedtls/platform.h>
#include <mbedtls/ssl.h>
#include <mbedtls/x509_crt.h>
#include <psa/crypto.h>

int32_t SystemNative_GetCryptographicallySecureRandomBytes(uint8_t* buffer, int32_t bufferLength);

// The results of the functions. An error of Mbed TLS is negative.
enum
{
    TlsOk = 0,
    TlsNeedData = 1,
    TlsClosed = 2,
};

enum
{
    TlsProtocol12 = 1,
    TlsProtocol13 = 2,
    MaxApplicationProtocols = 16,
    // The leaf, the intermediate certificates and the root.
    MaxPath = MBEDTLS_X509_MAX_INTERMEDIATE_CA + 2,
};

typedef struct
{
    mbedtls_ssl_context ssl;
    mbedtls_ssl_config config;
    const uint8_t* input;
    int32_t inputLength;
    uint8_t* output;
    int32_t outputLength;
    int32_t outputCapacity;
    char* protocolNames;
    const char* protocols[MaxApplicationProtocols + 1];
} TlsSession;

// A platform without a secure random source has no TLS: psa_crypto_init fails.
int mbedtls_platform_get_entropy(psa_driver_get_entropy_flags_t flags, size_t* estimateBits, unsigned char* output, size_t outputSize)
{
    if (flags != 0)
    {
        return PSA_ERROR_NOT_SUPPORTED;
    }
    if (outputSize > INT_MAX || SystemNative_GetCryptographicallySecureRandomBytes(output, (int32_t)outputSize) != 0)
    {
        return PSA_ERROR_INSUFFICIENT_ENTROPY;
    }
    *estimateBits = outputSize * 8;
    return 0;
}

mbedtls_ms_time_t mbedtls_ms_time(void)
{
    struct timeval now;
    gettimeofday(&now, NULL);
    return (mbedtls_ms_time_t)now.tv_sec * 1000 + now.tv_usec / 1000;
}

static pthread_mutex_t verifyLock = PTHREAD_MUTEX_INITIALIZER;
static bool verifying;
static time_t verifyTime;

time_t EmbeddedTlsTime(time_t* result)
{
    time_t now = verifyTime;
    if (!verifying)
    {
        // Not time(): Windows CE does not have it.
        struct timeval current;
        gettimeofday(&current, NULL);
        now = current.tv_sec;
    }
    if (result != NULL)
    {
        *result = now;
    }
    return now;
}

static int Send(void* context, const unsigned char* buffer, size_t length)
{
    TlsSession* session = context;
    if (length > (size_t)(INT_MAX / 2 - session->outputLength))
    {
        return MBEDTLS_ERR_SSL_INTERNAL_ERROR;
    }
    int32_t needed = session->outputLength + (int32_t)length;
    if (needed > session->outputCapacity)
    {
        uint8_t* output = realloc(session->output, (size_t)needed);
        if (output == NULL)
        {
            return MBEDTLS_ERR_SSL_ALLOC_FAILED;
        }
        session->output = output;
        session->outputCapacity = needed;
    }
    memcpy(session->output + session->outputLength, buffer, length);
    session->outputLength = needed;
    return (int)length;
}

static int Receive(void* context, unsigned char* buffer, size_t length)
{
    TlsSession* session = context;
    if (session->inputLength == 0)
    {
        return MBEDTLS_ERR_SSL_WANT_READ;
    }
    int32_t count = length < (size_t)session->inputLength ? (int32_t)length : session->inputLength;
    memcpy(buffer, session->input, (size_t)count);
    session->input += count;
    session->inputLength -= count;
    return count;
}

PALEXPORT void SystemNative_TlsDestroy(void* handle)
{
    TlsSession* session = handle;
    if (session != NULL)
    {
        mbedtls_ssl_free(&session->ssl);
        mbedtls_ssl_config_free(&session->config);
        free(session->output);
        free(session->protocolNames);
        free(session);
    }
}

// protocols has the names for ALPN, each with a zero at its end, and protocolsLength bytes in total.
// Returns an error of Mbed TLS or PSA. session is null then.
PALEXPORT int32_t SystemNative_TlsCreate(const char* serverName, int32_t versions, const char* protocols, int32_t protocolsLength, void** result)
{
    *result = NULL;
    psa_status_t status = psa_crypto_init();
    if (status != PSA_SUCCESS)
    {
        return status;
    }

    TlsSession* session = calloc(1, sizeof(TlsSession));
    if (session == NULL)
    {
        return MBEDTLS_ERR_SSL_ALLOC_FAILED;
    }
    mbedtls_ssl_init(&session->ssl);
    mbedtls_ssl_config_init(&session->config);
    int error = mbedtls_ssl_config_defaults(&session->config, MBEDTLS_SSL_IS_CLIENT, MBEDTLS_SSL_TRANSPORT_STREAM, MBEDTLS_SSL_PRESET_DEFAULT);
    // SslStream checks the certificate after the handshake, before it sends or returns data. The handshake itself
    // checks that the server has the private key of the certificate.
    mbedtls_ssl_conf_authmode(&session->config, MBEDTLS_SSL_VERIFY_NONE);
    mbedtls_ssl_conf_min_tls_version(&session->config, (versions & TlsProtocol12) != 0 ? MBEDTLS_SSL_VERSION_TLS1_2 : MBEDTLS_SSL_VERSION_TLS1_3);
    mbedtls_ssl_conf_max_tls_version(&session->config, (versions & TlsProtocol13) != 0 ? MBEDTLS_SSL_VERSION_TLS1_3 : MBEDTLS_SSL_VERSION_TLS1_2);

    if (error == 0 && protocolsLength > 0)
    {
        session->protocolNames = malloc((size_t)protocolsLength);
        if (session->protocolNames == NULL)
        {
            error = MBEDTLS_ERR_SSL_ALLOC_FAILED;
        }
        else
        {
            memcpy(session->protocolNames, protocols, (size_t)protocolsLength);
            int32_t count = 0;
            for (int32_t i = 0; i < protocolsLength && error == 0; i += (int32_t)strlen(session->protocolNames + i) + 1)
            {
                if (count == MaxApplicationProtocols)
                {
                    error = MBEDTLS_ERR_SSL_BAD_INPUT_DATA;
                }
                else
                {
                    session->protocols[count++] = session->protocolNames + i;
                }
            }
            if (error == 0)
            {
                error = mbedtls_ssl_conf_alpn_protocols(&session->config, session->protocols);
            }
        }
    }
    if (error == 0)
    {
        error = mbedtls_ssl_setup(&session->ssl, &session->config);
    }
    if (error == 0)
    {
        error = mbedtls_ssl_set_hostname(&session->ssl, serverName);
    }
    if (error != 0)
    {
        SystemNative_TlsDestroy(session);
        return error;
    }
    mbedtls_ssl_set_bio(&session->ssl, session, Send, Receive, NULL);
    *result = session;
    return TlsOk;
}

// Returns TlsOk once the handshake is complete. Bytes after it, which are data, are not consumed.
PALEXPORT int32_t SystemNative_TlsHandshake(void* handle, const uint8_t* input, int32_t inputLength, int32_t* consumed)
{
    TlsSession* session = handle;
    session->input = input;
    session->inputLength = inputLength;
    int result = mbedtls_ssl_handshake(&session->ssl);
    *consumed = inputLength - session->inputLength;
    session->input = NULL;
    session->inputLength = 0;
    return result == MBEDTLS_ERR_SSL_WANT_READ ? TlsNeedData : result;
}

// Fills the buffer, or reads until the input is at its end. The buffer can be the start of the input: the data of a
// record is smaller than the record, and a record is complete in Mbed TLS before its data gets into the buffer.
PALEXPORT int32_t SystemNative_TlsRead(void* handle, const uint8_t* input, int32_t inputLength, int32_t* consumed, uint8_t* buffer, int32_t bufferLength, int32_t* written)
{
    TlsSession* session = handle;
    session->input = input;
    session->inputLength = inputLength;
    *written = 0;
    int result = TlsOk;
    while (*written < bufferLength)
    {
        result = mbedtls_ssl_read(&session->ssl, buffer + *written, (size_t)(bufferLength - *written));
        if (result <= 0)
        {
            break;
        }
        *written += result;
        result = TlsOk;
    }
    *consumed = inputLength - session->inputLength;
    session->input = NULL;
    session->inputLength = 0;
    if (result == MBEDTLS_ERR_SSL_WANT_READ)
    {
        return TlsNeedData;
    }
    return result == MBEDTLS_ERR_SSL_PEER_CLOSE_NOTIFY ? TlsClosed : result;
}

PALEXPORT int32_t SystemNative_TlsWrite(void* handle, const uint8_t* buffer, int32_t length)
{
    TlsSession* session = handle;
    while (length > 0)
    {
        int result = mbedtls_ssl_write(&session->ssl, buffer, (size_t)length);
        if (result <= 0)
        {
            return result == 0 ? MBEDTLS_ERR_SSL_INTERNAL_ERROR : result;
        }
        buffer += result;
        length -= result;
    }
    return TlsOk;
}

PALEXPORT int32_t SystemNative_TlsShutdown(void* handle)
{
    return mbedtls_ssl_close_notify(&((TlsSession*)handle)->ssl);
}

PALEXPORT int32_t SystemNative_TlsSendAlert(void* handle, int32_t alert)
{
    return mbedtls_ssl_send_alert_message(&((TlsSession*)handle)->ssl, MBEDTLS_SSL_ALERT_LEVEL_FATAL, (unsigned char)alert);
}

// Copies the bytes for the server into the buffer if they fit, and returns how many there are.
PALEXPORT int32_t SystemNative_TlsTakeOutput(void* handle, uint8_t* buffer, int32_t length)
{
    TlsSession* session = handle;
    int32_t available = session->outputLength;
    if (available > 0 && available <= length)
    {
        memcpy(buffer, session->output, (size_t)available);
        // A connection that waits for its next request does not need the buffer.
        free(session->output);
        session->output = NULL;
        session->outputLength = 0;
        session->outputCapacity = 0;
    }
    return available;
}

// Returns the DER encoding of a certificate of the server, or null after the last one.
PALEXPORT const uint8_t* SystemNative_TlsGetPeerCertificate(void* handle, int32_t index, int32_t* length)
{
    const mbedtls_x509_crt* certificate = mbedtls_ssl_get_peer_cert(&((TlsSession*)handle)->ssl);
    while (certificate != NULL && index > 0)
    {
        certificate = certificate->next;
        index--;
    }
    *length = certificate != NULL ? (int32_t)certificate->raw.len : 0;
    return certificate != NULL ? certificate->raw.p : NULL;
}

PALEXPORT void SystemNative_TlsGetInfo(void* handle, int32_t* version, int32_t* cipherSuite, const char** protocol)
{
    mbedtls_ssl_context* ssl = &((TlsSession*)handle)->ssl;
    *version = mbedtls_ssl_get_version_number(ssl) == MBEDTLS_SSL_VERSION_TLS1_3 ? TlsProtocol13 : TlsProtocol12;
    *cipherSuite = mbedtls_ssl_get_ciphersuite_id_from_ssl(ssl);
    *protocol = mbedtls_ssl_get_alpn_protocol(ssl);
}

typedef struct
{
    const uint8_t* certificates;
    const int32_t* lengths;
    int32_t count;
    int32_t* path;
    uint32_t* flags;
    int32_t pathLength;
} VerifyContext;

static int VisitPath(void* context, mbedtls_x509_crt* certificate, int depth, uint32_t* flags)
{
    VerifyContext* verify = context;
    if (depth >= MaxPath)
    {
        return MBEDTLS_ERR_X509_FATAL_ERROR;
    }
    // The certificates were parsed without a copy.
    const uint8_t* start = verify->certificates;
    for (int32_t i = 0; i < verify->count; start += verify->lengths[i++])
    {
        if (start == certificate->raw.p)
        {
            verify->path[depth] = i;
            verify->flags[depth] = *flags;
            if (depth >= verify->pathLength)
            {
                verify->pathLength = depth + 1;
            }
            return 0;
        }
    }
    return MBEDTLS_ERR_X509_FATAL_ERROR;
}

// Builds and checks the chain of the first certificate. certificates has the DER encodings of all certificates, the
// trusted ones last. path and flags have room for ten certificates. They get the numbers of the certificates of the
// chain, the first one of the input first, with the MBEDTLS_X509_BADCERT_* flags of each.
// Returns the length of the chain, or a negative error if there is none. A chain is only good if all flags are zero.
PALEXPORT int32_t SystemNative_TlsVerifyChain(const uint8_t* certificates, const int32_t* lengths, int32_t count, int32_t trustedCount, int64_t unixTime, int32_t* path, uint32_t* flags)
{
    psa_status_t status = psa_crypto_init();
    if (status != PSA_SUCCESS)
    {
        return status;
    }

    mbedtls_x509_crt chain;
    mbedtls_x509_crt trusted;
    mbedtls_x509_crt_init(&chain);
    mbedtls_x509_crt_init(&trusted);
    int result = 0;
    const uint8_t* start = certificates;
    for (int32_t i = 0; i < count && result == 0; start += lengths[i++])
    {
        mbedtls_x509_crt* list = i >= count - trustedCount ? &trusted : &chain;
        int error = mbedtls_x509_crt_parse_der_nocopy(list, start, (size_t)lengths[i]);
        // Mbed TLS does not know all algorithms and extensions. It cannot use such a certificate in the chain.
        if (error == MBEDTLS_ERR_X509_ALLOC_FAILED || error == PSA_ERROR_INSUFFICIENT_MEMORY || (error != 0 && i == 0))
        {
            result = error;
        }
    }

    if (result == 0)
    {
        VerifyContext context = { certificates, lengths, count, path, flags, 0 };
        uint32_t allFlags = 0;
        pthread_mutex_lock(&verifyLock);
        verifyTime = (time_t)unixTime;
        verifying = true;
        result = mbedtls_x509_crt_verify(&chain, &trusted, NULL, NULL, &allFlags, VisitPath, &context);
        verifying = false;
        pthread_mutex_unlock(&verifyLock);
        if (result == 0 || result == MBEDTLS_ERR_X509_CERT_VERIFY_FAILED)
        {
            result = context.pathLength > 0 ? context.pathLength : MBEDTLS_ERR_X509_FATAL_ERROR;
        }
    }
    mbedtls_x509_crt_free(&chain);
    mbedtls_x509_crt_free(&trusted);
    return result;
}
