#import <AppKit/AppKit.h>
#import <LocalAuthentication/LocalAuthentication.h>
#import <Security/Security.h>
#include <sys/socket.h>
#include <sys/un.h>
#include <unistd.h>
#include <libproc.h>

// An ephemeral private key never needs a persistent Keychain item.
#define STUDIO_ECIES kSecKeyAlgorithmECIESEncryptionCofactorX963SHA256AESGCM
SecKeyRef studio_wrap(int enclave, const uint8_t *key, uint8_t *output, int *capacity) {
    @autoreleasepool {
        NSMutableDictionary *attributes = [@{
            (__bridge id)kSecAttrKeyType: (__bridge id)kSecAttrKeyTypeECSECPrimeRandom,
            (__bridge id)kSecAttrKeySizeInBits: @256
        } mutableCopy];
        if (enclave) {
            SecAccessControlRef control = SecAccessControlCreateWithFlags(NULL,
                kSecAttrAccessibleWhenUnlockedThisDeviceOnly, kSecAccessControlPrivateKeyUsage, NULL);
            if (!control) return NULL;
            attributes[(__bridge id)kSecAttrTokenID] = (__bridge id)kSecAttrTokenIDSecureEnclave;
            attributes[(__bridge id)kSecPrivateKeyAttrs] = @{
                (__bridge id)kSecAttrIsPermanent: @NO,
                (__bridge id)kSecAttrAccessControl: CFBridgingRelease(control)
            };
        }
        SecKeyRef priv = SecKeyCreateRandomKey((__bridge CFDictionaryRef)attributes, NULL);
        if (!priv) return NULL;
        SecKeyRef pub = SecKeyCopyPublicKey(priv);
        CFDataRef source = CFDataCreateWithBytesNoCopy(NULL, key, 32, kCFAllocatorNull);
        CFDataRef sealed = pub && source && SecKeyIsAlgorithmSupported(priv, kSecKeyOperationTypeDecrypt, STUDIO_ECIES)
            ? SecKeyCreateEncryptedData(pub, STUDIO_ECIES, source, NULL) : NULL;
        if (pub) CFRelease(pub);
        if (source) CFRelease(source);
        if (!sealed || CFDataGetLength(sealed) > *capacity) {
            if (sealed) CFRelease(sealed);
            CFRelease(priv);
            return NULL;
        }
        *capacity = (int)CFDataGetLength(sealed);
        memcpy(output, CFDataGetBytePtr(sealed), *capacity);
        CFRelease(sealed);
        return priv;
    }
}

int studio_unwrap(SecKeyRef priv, const uint8_t *input, int count, uint8_t *output) {
    @autoreleasepool {
        CFDataRef sealed = CFDataCreateWithBytesNoCopy(NULL, input, count, kCFAllocatorNull);
        if (!sealed) return 0;
        CFDataRef plain = SecKeyCreateDecryptedData(priv, STUDIO_ECIES, sealed, NULL);
        CFRelease(sealed);
        if (!plain) return 0;
        int valid = CFDataGetLength(plain) == 32;
        if (valid) memcpy(output, CFDataGetBytePtr(plain), 32);
        CFRelease(plain);
        return valid;
    }
}

void studio_release(SecKeyRef key) { CFRelease(key); }

// Called on a worker thread. LAContext delivers the reply on its own queue.
int studio_touch(const char *reason) {
    @autoreleasepool {
        LAContext *context = [LAContext new];
        LAPolicy policy = LAPolicyDeviceOwnerAuthenticationWithBiometrics;
        if (![context canEvaluatePolicy:policy error:NULL] || context.biometryType != LABiometryTypeTouchID) return 0;
        if (!reason) return 1;
        context.localizedFallbackTitle = @"";
        dispatch_semaphore_t done = dispatch_semaphore_create(0);
        __block BOOL accepted = NO;
        [context evaluatePolicy:policy localizedReason:[NSString stringWithUTF8String:reason]
            reply:^(BOOL success, NSError *error) {
                accepted = success;
                dispatch_semaphore_signal(done);
            }];
        if (dispatch_semaphore_wait(done, dispatch_time(DISPATCH_TIME_NOW, 60 * NSEC_PER_SEC))) {
            [context invalidate];
            return 0;
        }
        return accepted;
    }
}

static NSMutableArray *tokens;
static id screenToken, unlockToken;
void studio_watch(void (*changed)(int)) {
    NSNotificationCenter *workspace = NSWorkspace.sharedWorkspace.notificationCenter;
    for (id token in tokens) [workspace removeObserver:token];
    tokens = nil;
    NSDistributedNotificationCenter *center = NSDistributedNotificationCenter.defaultCenter;
    if (screenToken) [center removeObserver:screenToken];
    if (unlockToken) [center removeObserver:unlockToken];
    screenToken = unlockToken = nil;
    if (!changed) return;
    tokens = [NSMutableArray array];
    __block BOOL screenLocked = NO;
    for (NSString *name in @[NSWorkspaceSessionDidResignActiveNotification, NSWorkspaceWillSleepNotification,
                              NSWorkspaceScreensDidSleepNotification]) {
        [tokens addObject:[workspace addObserverForName:name object:nil queue:NSOperationQueue.mainQueue
            usingBlock:^(NSNotification *note) { changed(1); }]];
    }
    for (NSString *name in @[NSWorkspaceSessionDidBecomeActiveNotification, NSWorkspaceDidWakeNotification,
                              NSWorkspaceScreensDidWakeNotification]) {
        [tokens addObject:[workspace addObserverForName:name object:nil queue:NSOperationQueue.mainQueue
            usingBlock:^(NSNotification *note) { if (!screenLocked) changed(0); }]];
    }
    screenToken = [center addObserverForName:@"com.apple.screenIsLocked" object:nil queue:NSOperationQueue.mainQueue
        usingBlock:^(NSNotification *note) { screenLocked = YES; changed(1); }];
    unlockToken = [center addObserverForName:@"com.apple.screenIsUnlocked" object:nil queue:NSOperationQueue.mainQueue
        usingBlock:^(NSNotification *note) { screenLocked = NO; changed(0); }];
}

// Only enable key import for the system OpenSSH agent.
int studio_peer(int fd) {
    uid_t uid;
    gid_t gid;
    if (getpeereid(fd, &uid, &gid) || uid != geteuid()) return -1;
    pid_t pid;
    socklen_t len = sizeof(pid);
    char path[PROC_PIDPATHINFO_MAXSIZE];
    if (!getsockopt(fd, SOL_LOCAL, LOCAL_PEERPID, &pid, &len) && pid > 0 &&
        proc_pidpath(pid, path, sizeof(path)) > 0 && !strcmp(path, "/usr/bin/ssh-agent")) return pid;
    return 0;
}
