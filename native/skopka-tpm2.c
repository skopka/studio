// Transient TPM objects only. The Linux resource manager disposes them on fd close.
#include <stdlib.h>
#include <string.h>
#include <tss2/tss2_esys.h>
#include <tss2/tss2_tctildr.h>

struct session {
    TSS2_TCTI_CONTEXT *transport;
    ESYS_CONTEXT *esys;
    ESYS_TR key;
};

void skopka_tpm_close(struct session *s)
{
    if (!s) return;
    if (s->key != ESYS_TR_NONE) Esys_FlushContext(s->esys, s->key);
    if (s->esys) Esys_Finalize(&s->esys);
    if (s->transport) Tss2_TctiLdr_Finalize(&s->transport);
    free(s);
}

struct session *skopka_tpm_open(const char *device, unsigned char modulus[256])
{
    const ESYS_TR none = ESYS_TR_NONE, auth = ESYS_TR_PASSWORD;
    const TPMA_OBJECT fixed = TPMA_OBJECT_FIXEDTPM | TPMA_OBJECT_FIXEDPARENT |
        TPMA_OBJECT_SENSITIVEDATAORIGIN | TPMA_OBJECT_USERWITHAUTH | TPMA_OBJECT_NODA;
    const TPM2B_SENSITIVE_CREATE sensitive = {0};
    const TPM2B_DATA outside = {0};
    const TPML_PCR_SELECTION pcrs = {0};
    const TPM2B_PUBLIC parent_template = { .publicArea = {
        .type = TPM2_ALG_ECC, .nameAlg = TPM2_ALG_SHA256,
        .objectAttributes = fixed | TPMA_OBJECT_RESTRICTED | TPMA_OBJECT_DECRYPT,
        .parameters.eccDetail = {
            .symmetric = { .algorithm = TPM2_ALG_AES, .keyBits.aes = 128, .mode.aes = TPM2_ALG_CFB },
            .scheme.scheme = TPM2_ALG_NULL, .curveID = TPM2_ECC_NIST_P256, .kdf.scheme = TPM2_ALG_NULL }
    }};
    const TPM2B_PUBLIC key_template = { .publicArea = {
        .type = TPM2_ALG_RSA, .nameAlg = TPM2_ALG_SHA256, .objectAttributes = fixed | TPMA_OBJECT_DECRYPT,
        .parameters.rsaDetail = { .symmetric.algorithm = TPM2_ALG_NULL,
            .scheme.scheme = TPM2_ALG_OAEP, .scheme.details.oaep.hashAlg = TPM2_ALG_SHA256, .keyBits = 2048 }
    }};
    struct session *s = calloc(1, sizeof(*s));
    if (!s) return NULL;
    s->key = none;
    ESYS_TR parent = none;
    TPM2B_PUBLIC *pub = NULL;
    TPM2B_PRIVATE *priv = NULL;
    int ok = Tss2_TctiLdr_Initialize(device, &s->transport) == 0 &&
        Esys_Initialize(&s->esys, s->transport, NULL) == 0 &&
        Esys_CreatePrimary(s->esys, ESYS_TR_RH_NULL, auth, none, none, &sensitive, &parent_template,
            &outside, &pcrs, &parent, NULL, NULL, NULL, NULL) == 0 &&
        Esys_Create(s->esys, parent, auth, none, none, &sensitive, &key_template, &outside, &pcrs,
            &priv, &pub, NULL, NULL, NULL) == 0 &&
        pub->publicArea.unique.rsa.size == 256 &&
        Esys_Load(s->esys, parent, auth, none, none, priv, pub, &s->key) == 0;
    if (ok) memcpy(modulus, pub->publicArea.unique.rsa.buffer, 256);
    Esys_Free(pub);
    Esys_Free(priv);
    if (parent != none) Esys_FlushContext(s->esys, parent);
    if (!ok) { skopka_tpm_close(s); return NULL; }
    return s;
}

int skopka_tpm_decrypt(struct session *s, const unsigned char wrapped[256], unsigned char key[32])
{
    TPM2B_PUBLIC_KEY_RSA input = { .size = 256 }, *plain = NULL;
    memcpy(input.buffer, wrapped, input.size);
    const TPMT_RSA_DECRYPT scheme = { .scheme = TPM2_ALG_OAEP, .details.oaep.hashAlg = TPM2_ALG_SHA256 };
    const TPM2B_DATA label = {0};
    int ok = Esys_RSA_Decrypt(s->esys, s->key, ESYS_TR_PASSWORD, ESYS_TR_NONE, ESYS_TR_NONE,
        &input, &scheme, &label, &plain) == 0 && plain->size == 32;
    if (ok) memcpy(key, plain->buffer, 32);
    if (plain) { explicit_bzero(plain, sizeof(*plain)); Esys_Free(plain); }
    return ok;
}
