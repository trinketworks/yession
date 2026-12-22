module Fable.Jose

// Fable bindings to the `jose` npm package — the de-facto standard JavaScript JWT/JWKS
// library, built on WebCrypto. This is the binding layer only, mirroring how
// `Fable.Dockerode` wraps dockerode: it declares the slice of jose's surface the OIDC
// provider uses and nothing more.
//
// Keys are WebCrypto `CryptoKey` objects. Generated with `extractable = false`, the
// private key cannot be exported by ANY code path — `exportJWK`/`crypto.subtle.exportKey`
// throw — so it exists only in process memory and dies with the process. That is an
// API-level guarantee (WebCrypto), not memory encryption.
//
// Fable-only: `dotnet build` type-checks it; Fable emits the JS that runs on Node.

open Fable.Core

/// An opaque WebCrypto CryptoKey (public or private half of a keypair).
type [<AllowNullLiteral>] CryptoKey =
    abstract ``type`` : string
    abstract extractable : bool

type [<AllowNullLiteral>] KeyPair =
    abstract publicKey : CryptoKey
    abstract privateKey : CryptoKey

/// `generateKeyPair`'s options: the slice used.
type GenerateKeyPairOptions =
    /// Whether the PRIVATE key may be exported. `false` is the invariant the provider
    /// relies on; the public key stays exportable regardless (it must be, for JWKS).
    abstract extractable : bool with get, set

/// Generate a keypair for the given JWS algorithm (e.g. "RS256" → RSASSA-PKCS1-v1_5 with a
/// 2048-bit modulus, jose's default).
[<Import("generateKeyPair", "jose")>]
let generateKeyPair (alg: string) (options: GenerateKeyPairOptions) : JS.Promise<KeyPair> = jsNative

/// A key's JWK as jose exports one: its parameters and nothing else. jose strips `ext`,
/// `key_ops`, `alg` and `use` on the way out, so what a key set says about a key's use is
/// the publisher's to write. Which parameters are present is the key type's: an OKP key
/// (Ed25519) carries `crv` and `x`, an EC key `crv`, `x` and `y`, an RSA key `n` and `e`.
/// The private parameters (`d` and RSA's) are deliberately not declared: nothing that reads
/// a JWK here may read one, and a non-extractable private key never exports (below).
type [<AllowNullLiteral>] Jwk =
    abstract kty : string
    abstract crv : string option
    abstract x : string option
    abstract y : string option
    abstract n : string option
    abstract e : string option

/// Export a key as a JWK object. Throws on a non-extractable private key — which is the
/// invariant the provider relies on (only the public key can ever reach `/jwks`).
[<Import("exportJWK", "jose")>]
let exportJWK (key: CryptoKey) : JS.Promise<Jwk> = jsNative

/// The RFC 7638 thumbprint of a public key (SHA-256, base64url): an id that names the key's
/// parameters, so two publishers of one key give it one id.
[<Import("calculateJwkThumbprint", "jose")>]
let calculateJwkThumbprint (jwk: Jwk) : JS.Promise<string> = jsNative

/// The claims a token is started with, before the builder's setters add the registered
/// ones (`iss`, `sub`, `aud`, `iat`, `exp`). Opaque: which claims those are is the issuer's
/// to say, not this binding's, so a payload is made from JSON text an encoder wrote.
type JwtPayload =
    interface end

[<RequireQualifiedAccess>]
module JwtPayload =

    /// A payload from the JSON text of its claims.
    let ofJson (text: string) : JwtPayload = JS.JSON.parse text |> unbox

/// The JWS protected header a token is signed under: the slice used.
type JwsHeaderParameters =
    /// The JWS algorithm — the one the signing key was generated for.
    abstract alg : string with get, set
    /// Which key in the published set verifies this token.
    abstract kid : string with get, set

/// The `new SignJWT(payload)` builder: chain claim setters, then sign with a private key.
type [<AllowNullLiteral>] SignJwt =
    abstract setProtectedHeader : JwsHeaderParameters -> SignJwt
    abstract setIssuer : string -> SignJwt
    abstract setSubject : string -> SignJwt
    abstract setAudience : string -> SignJwt
    abstract setIssuedAt : unit -> SignJwt
    /// e.g. "10m" — relative expiry.
    abstract setExpirationTime : string -> SignJwt
    abstract sign : CryptoKey -> JS.Promise<string>

/// The `SignJWT` class, as the one thing done with it: construct a builder.
type private SignJwtClass =
    [<EmitConstructor>]
    abstract Create : payload: JwtPayload -> SignJwt

[<Import("SignJWT", "jose")>]
let private signJwtClass : SignJwtClass = jsNative

/// Start a signing builder over the given payload claims.
let signJwt (payload: JwtPayload) : SignJwt = signJwtClass.Create payload

/// A key as a key set publishes it: the key's parameters (`Jwk` above) plus what a verifier
/// selects it by — `kid`, `alg` and `use` (RFC 7517 §4). The input half of `Jwk`: jose
/// strips the selection parameters on export, and a key set is where they are written back.
/// A parameter this key type does not have is left unset, which is what absent means.
type PublishedJwk =
    abstract kty : string with get, set
    abstract crv : string with get, set
    abstract x : string with get, set
    abstract y : string with get, set
    abstract n : string with get, set
    abstract e : string with get, set
    abstract kid : string with get, set
    abstract alg : string with get, set
    abstract ``use`` : string with get, set

/// A JWKS document (RFC 7517 §5), as `createLocalJWKSet` takes one.
type JsonWebKeySet =
    abstract keys : PublishedJwk[] with get, set

/// What `createLocalJWKSet` answers: a function jose calls with a token's protected header
/// to pick the key that verifies it. Opaque: only jose makes one, and only jose calls it.
type KeySetResolver =
    interface end

/// Build a key resolver over a JWKS document.
[<Import("createLocalJWKSet", "jose")>]
let createLocalJWKSet (jwks: JsonWebKeySet) : KeySetResolver = jsNative

/// `jwtVerify`'s options: the slice used. Each claim named here is REQUIRED to match — a
/// token whose `iss` or `aud` differs is rejected, as is one that lacks the claim.
type JwtVerifyOptions =
    /// The expected `iss`.
    abstract issuer : string with get, set
    /// The expected `aud` — one of the token's audiences, when it names several.
    abstract audience : string with get, set

/// A verified token's claims: the slice read back. Optional because jose verifies only what
/// `JwtVerifyOptions` asked of it (and the registered time claims): a claim nobody asked
/// about may be absent from a token that verified. Any claim beyond the registered ones is
/// the issuer's, read by decoding `JwtClaims.json`.
type [<AllowNullLiteral>] JwtClaims =
    abstract sub : string option

[<RequireQualifiedAccess>]
module JwtClaims =

    /// The claims as JSON text, for a decoder to read.
    let json (claims: JwtClaims) : string = JS.JSON.stringify claims

type [<AllowNullLiteral>] JwtVerifyResult =
    abstract payload : JwtClaims

/// Verify a JWT's signature, against the key the set resolves for its header, and its
/// standard claims against `options`. Rejects (promise) on any failure.
[<Import("jwtVerify", "jose")>]
let jwtVerify (jwt: string) (keySet: KeySetResolver) (options: JwtVerifyOptions) : JS.Promise<JwtVerifyResult> = jsNative
