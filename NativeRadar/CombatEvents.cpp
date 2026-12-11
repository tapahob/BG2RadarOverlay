#include <windows.h>
#include <MinHook.h>
#include <intrin.h>
#include <array>
#include <atomic>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <string>

// The call-site adapters leave the FeedBack entry intact: EEex locates
// that function by its original prologue, even when it starts after this ASI.
extern "C" {
void backstabFeedbackSite(), sneakAttackFeedbackSite(), meleeIneffectiveSite(), rangedIneffectiveSite();
void *backstabResume, *sneakAttackResume, *meleeResume, *rangedResume;
}

namespace {
using Byte = unsigned char;
enum Kind { Normal, Miss, Critical, Fire, Cold, Acid, Lightning, Magic, Backstab, BackstabCritical, WeaponIneffective, CastState };
// A wrapping producer invalidates the slot before touching it. The reader checks its
// sequence on both sides of the payload read and never holds a lock in the game.
struct Event { uint64_t tick; int actor, kind, damage; float x, y; int reserved; };
struct Slot { LONG64 sequence; Event event; };
struct Stream { LONG64 cursor; Slot slots[128]; };
static_assert(sizeof(Slot) == 40 && offsetof(Stream, slots) == 8);
std::atomic<Stream*> currentStream{};
std::mutex publishLock;

template<class T> T field(const void* object, size_t offset) {
    T value;
    std::memcpy(&value, static_cast<const Byte*>(object) + offset, sizeof(value));
    return value;
}

bool isPartyMember(const void* game, int actor) {
    // CInfGame's six portrait IDs track party membership even under charm.
    for (int slot = 0; slot < 6; ++slot)
        if (field<int>(game, 0x6618 + slot * sizeof(int)) == actor) return true;
    return false;
}

void emit(Event event) {
    auto stream = currentStream.load();
    if (!stream) return;
    std::lock_guard<std::mutex> guard(publishLock);
    auto sequence = stream->cursor + 1;
    auto& slot = stream->slots[(sequence - 1) % 128];
    InterlockedExchange64(&slot.sequence, 0);
    slot.event = event;
    InterlockedExchange64(&slot.sequence, sequence);
    InterlockedExchange64(&stream->cursor, sequence);
}

void project(Byte* area, int actor, Kind kind, int damage, int worldX, int worldY) {
    auto camera = area + 0x5C8;
    int width = field<int>(camera, 0x80) - field<int>(camera, 0x78);
    int height = field<int>(camera, 0x84) - field<int>(camera, 0x7C);
    if (width <= 0 || height <= 0) return;
    float x = float((double(worldX) - field<int>(camera, 0xC0)) / width);
    float y = float((double(worldY) - field<int>(camera, 0xC4)) / height);
    if (x < 0 || x > 1 || y < 0 || y > 1) return;
    emit({GetTickCount64(), actor, kind, damage, x, y, 0});
}

// SendSpecificMessage prefixes FF/type/subtype. The stock message handler discards
// unknown types. Only overlay data crosses the session, never pointers or screen pixels.
struct PeerEvent {
    uint32_t magic = 0x31524452; // RDR1
    int player, object, kind, damage, x, y;
    char area[8], spell[8];
};
static_assert(sizeof(PeerEvent) == 44);
constexpr Byte peerType = 0xF2, peerSubtype = 1;
using SendSpecific = Byte (*)(void*, const void*, unsigned, Byte, Byte, const void*, unsigned);
using FetchMessage = Byte* (*)(void*, int*, int*, unsigned*);
using FindRemote = int (*)(void*, int, int, int*);
using UpdateSprite = void (*)(void*);
Byte** chitin;
SendSpecific sendSpecific;
FetchMessage fetchMessage;
FindRemote findRemote;
UpdateSprite updateSprite;

Byte* session() {
    if (!chitin || !*chitin) return nullptr;
    auto net = *chitin + 0x218;
    return field<Byte>(net, 0xB1) == 1 ? net : nullptr;
}

void broadcast(Byte* net, const void* sprite, Byte* area, Kind kind, int damage, int x, int y, uint64_t spell = 0) {
    PeerEvent event{};
    event.player = field<int>(sprite, 0x50);
    event.object = field<int>(sprite, 0x54);
    event.kind = kind;
    event.damage = damage;
    event.x = x;
    event.y = y;
    std::memcpy(event.area, area + 0x204, 8);
    std::memcpy(event.spell, &spell, 8);
    // The broadcast path skips self and does not consult the player-name argument.
    sendSpecific(net, nullptr, 0x100, peerType, peerSubtype, &event, sizeof(event));
}

void receivePeer(const Byte* data, unsigned size, Byte* game) {
    if (!game || !data || size != 3 + sizeof(PeerEvent) || data[0] != 0xff ||
        data[1] != peerType || data[2] != peerSubtype) return;
    PeerEvent e;
    std::memcpy(&e, data + 3, sizeof(e));
    if (e.magic != PeerEvent{}.magic || unsigned(e.kind) > CastState) return;
    auto visible = field<Byte>(game, 0x6590);
    if (visible >= 12) return;
    auto area = field<Byte*>(game, 0x6598 + 8 * visible);
    if (!area || std::memcmp(e.area, area + 0x204, 8)) return;
    int actor;
    bool mapped = findRemote(game + 0x6500, e.player, e.object, &actor) != 0;
    if (e.kind == CastState) {
        if (!mapped) return; // A label follows a specific sprite. Active casts are refreshed.
        Event state{GetTickCount64(), actor, CastState, field<int>(game, 0x3FA0)};
        // Cast slots carry a resref in the eight bytes used for an impact's anchor.
        std::memcpy(reinterpret_cast<Byte*>(&state) + offsetof(Event, x), e.spell, 8);
        emit(state);
    } else if (e.damage > 0 || e.kind == Miss || e.kind == WeaponIneffective) {
        // After joining or reloading, object mappings can lag behind the visible area.
        // The impact already has a world anchor. Its actor ID is only used for stacking.
        project(area, mapped ? actor : -1, Kind(e.kind), e.damage, e.x, e.y);
    }
}

Byte* onFetch(void* net, int* from, int* to, unsigned* size) {
    auto data = fetchMessage(net, from, to, size);
    if (data && *size == 3 + sizeof(PeerEvent) && net == session())
        receivePeer(data, *size, field<Byte*>(*chitin, 0x1090));
    return data;
}

// Refresh from the sprite's current state. A newer cast replaces pending clears.
// Only actors casting or finishing a cast occupy a slot.
struct CastAnnouncements {
    struct Entry { int actor; uint64_t ref, tick; unsigned clearsLeft; };
    std::array<Entry, 128> recent{};
    size_t count = 0;

    bool due(int actor, uint64_t ref, uint64_t now) {
        constexpr unsigned refreshMs = 250;
        size_t i = 0;
        while (i < count && recent[i].actor != actor) ++i;
        if (i == count) {
            if (!ref) return false;
            if (count < recent.size()) ++count;
            else {
                i = 0;
                for (size_t j = 1; j < count; ++j)
                    if (recent[j].tick < recent[i].tick) i = j;
            }
        } else {
            auto& previous = recent[i];
            if (previous.ref == ref && now - previous.tick < refreshMs) return false;
            if (!ref && !previous.ref) {
                previous.tick = now;
                if (--previous.clearsLeft == 0) recent[i] = recent[--count];
                return true;
            }
        }
        recent[i] = {actor, ref, now, ref ? 0u : 2u};
        return true;
    }
};

void onUpdateSprite(void* sprite) {
    static thread_local CastAnnouncements casts;
    auto net = session();
    if (!net) casts.count = 0;
    else if (field<int>(sprite, 0x50) == field<int>(net, 0x15C)) {
        auto area = field<Byte*>(sprite, 0x18);
        auto spell = field<int>(sprite, 0x4998) ? field<Byte*>(sprite, 0x4AE0) : nullptr;
        uint64_t ref = spell ? field<uint64_t>(spell, 8) : 0;
        int actor = field<int>(sprite, 0x48);
        if (area && casts.due(actor, ref, GetTickCount64()))
            broadcast(net, sprite, area, CastState, 0, 0, 0, ref);
    }
    updateSprite(sprite);
}

void publish(void* sprite, Kind kind, int damage, const void* attacker = nullptr) {
    if (!currentStream.load() || !sprite) return;
    auto area = field<Byte*>(sprite, 0x18);
    if (!area) return;
    auto game = field<Byte*>(area, 0x228);
    if (!game) return;
    int actor = field<int>(sprite, 0x48);
    constexpr Byte hostileCutoff = 200; // EVILCUTOFF in EA.IDS
    if (kind == WeaponIneffective && attacker && field<Byte>(attacker, 0x38) >= hostileCutoff &&
        isPartyMember(game, actor)) return;
    int worldX = field<int>(sprite, 0xC);
    // Match the height of the engine's floating text.
    int worldY = field<int>(sprite, 0x10) - field<int>(sprite, 0x14) - 55;
    if (auto net = session()) broadcast(net, sprite, area, kind, damage, worldX, worldY);
    auto visible = field<Byte>(game, 0x6590);
    if (visible >= 12 || field<void*>(game, 0x6598 + 8 * visible) != area) return;
    project(area, actor, kind, damage, worldX, worldY);
}

Kind damageKind(uint32_t flags) {
    if (flags & (0x0008 | 0x0200)) return Fire;
    if (flags & (0x0002 | 0x0400)) return Cold;
    if (flags & 0x0001) return Acid;
    if (flags & 0x0004) return Lightning;
    if (flags & 0x0040) return Magic;
    return Normal;
}

using WeaponDamage = void* (*)(void*, void*, void*, int, int, void*, short, short, void*, int);
using Feedback = void (*)(void*, unsigned, int, int, int, unsigned, int, void*);
WeaponDamage weaponDamage;
Feedback feedback;

struct WeaponRoll { void* attacker; void* target; bool backstab = false; };
thread_local WeaponRoll* activeRoll;
constexpr uint32_t BackstabMark = 0x52425354, BackstabCritMark = 0x52425343;

// Observe successful classic backstab or 3E sneak attack feedback while constructing this
// one base damage effect. Nested rolls and on-hit riders remain independent.
void* onWeaponDamage(void* attacker, void* weapon, void* launcher, int attack, int critical,
        void* targetType, short facing, short myFacing, void* target, int lastSwing) {
    WeaponRoll roll{attacker, target};
    auto parent = activeRoll;
    activeRoll = &roll;
    void* effect = weaponDamage(attacker, weapon, launcher, attack, critical, targetType,
        facing, myFacing, target, lastSwing);
    activeRoll = parent;
    if (roll.backstab && effect && field<int>(effect, 0x10) == 12 && field<int>(effect, 0x6C) == 0) {
        // This unused base-weapon parameter travels with projectile/effect copies.
        // The EEex critical listener also leaves an already claimed parameter intact.
        uint32_t mark = critical ? BackstabCritMark : BackstabMark;
        std::memcpy(static_cast<Byte*>(effect) + 0x6C, &mark, sizeof(mark));
    }
    return effect;
}
using Hit = Byte (*)(void*, void*, void*, int, int*, int);
using Apply = int (*)(void*, void*);
using DisplayDamage = void (*)(void*, void*, int);
using Copy = void* (*)(void*);
using ProjectileAdd = void (*)(void*, void*);
using MessageAdd = short (*)(void*, void*, int);
Hit hit;
Apply apply;
DisplayDamage displayDamage;
Copy copyEffect;
ProjectileAdd projectileAdd;
MessageAdd messageAdd;
void* rangedReturn;
void* meleeReturn;
thread_local bool criticalRoll;

// Match the actual weapon effect (also through projectile copies). An elemental rider
// or another attacker hitting the same victim must never consume its critical roll.
struct Mark { void* effect; int source, target; uint64_t time; };
std::array<Mark, 128> marks{};
size_t nextMark;
std::mutex marksLock;

void record(void* effect, bool critical) {
    if (!effect) return;
    std::lock_guard<std::mutex> guard(marksLock);
    for (auto& mark : marks) if (mark.effect == effect) mark.effect = nullptr;
    if (critical) marks[nextMark++ % marks.size()] = {
        effect, field<int>(effect, 0x110), field<int>(effect, 0x150), GetTickCount64()};
}
bool marked(void* effect, bool consume) {
    std::lock_guard<std::mutex> guard(marksLock);
    for (auto& mark : marks) {
        if (mark.effect != effect) continue;
        bool valid = GetTickCount64() - mark.time < 30000 &&
            mark.source == field<int>(effect, 0x110) && mark.target == field<int>(effect, 0x150);
        if (consume || !valid) mark.effect = nullptr;
        return valid;
    }
    return false;
}
bool useEEexCriticalMarks;
bool criticalDamage(void* effect) {
    // CGameEffectBase starts at +8. Its m_effectAmount5 (+0x64) is set on
    // the base weapon effect by M_RDRCRT.lua, independently of other riders.
    if (useEEexCriticalMarks) return field<uint32_t>(effect, 0x6C) == 0x52435254;
    return marked(effect, true);
}
Kind resolvedKind(void* effect) {
    bool critical = criticalDamage(effect); // also retires any native roll mark
    switch (field<uint32_t>(effect, 0x6C)) {
        case BackstabMark: return Backstab;
        case BackstabCritMark: return BackstabCritical;
        default: return critical ? Critical : damageKind(field<uint32_t>(effect, 0x20) >> 16);
    }
}
Byte onHit(void* actor, void* victim, void* item, int attack, int* crit, int left) {
    Byte landed = hit(actor, victim, item, attack, crit, left);
    criticalRoll = landed && crit && *crit;
    if (!landed) publish(victim, Miss, 0);
    return landed;
}
void onProjectileAdd(void* projectile, void* effect) {
    if (_ReturnAddress() == rangedReturn) record(effect, criticalRoll);
    projectileAdd(projectile, effect);
}
short onMessageAdd(void* handler, void* message, int force) {
    if (_ReturnAddress() == meleeReturn && message) record(field<void*>(message, 0x10), criticalRoll);
    return messageAdd(handler, message, force);
}
void* onCopy(void* effect) {
    void* clone = copyEffect(effect);
    record(clone, marked(effect, false));
    return clone;
}

struct DamageScope {
    void* effect;
    void* target;
    DamageScope* parent;
    Kind kind;
    bool reported = false;
    int nestedLoss = 0;
};
thread_local DamageScope* activeDamage;

void onDisplayDamage(void* effect, void* target, int resisted) {
    auto scope = activeDamage;
    while (scope && scope->effect != effect) scope = scope->parent;
    if (scope) scope->reported = true;

    // DisplayDamageAmount formats the AMOUNT token from m_effectAmount here.
    // RESISTED and ORIGDMG are separate tokens. The engine can still clamp HP
    // or apply other effects after this call, especially on a killing blow.
    int amount = field<int32_t>(effect, 0x1C);
    if (amount > 0) {
        publish(target, scope ? scope->kind : resolvedKind(effect), amount);
    }
    displayDamage(effect, target, resisted);
}

int onApply(void* effect, void* target) {
    DamageScope scope{effect, target, activeDamage, resolvedKind(effect)};
    activeDamage = &scope;
    int before = field<int16_t>(target, 0x57C);
    int result = apply(effect, target);
    activeDamage = scope.parent;
    // Silent and set-HP effects can bypass DisplayDamageAmount. Only these
    // use the observed loss, excluding any nested hit on the same target.
    int lost = before - field<int16_t>(target, 0x57C);
    for (auto parent = scope.parent; parent; parent = parent->parent) {
        if (parent->target == target) { parent->nestedLoss += lost; break; }
    }
    lost -= scope.nestedLoss;
    if (!scope.reported && before > 0 && lost > 0) publish(target, scope.kind, lost);
    return result;
}

struct Build { int hit, apply, displayDamage, projectile, message, copy, swing, weaponDamage, feedback, timeSync, send, fetch, find, update; };
// EEex function_names.db for the x64 Enhanced Editions. Check both the function
// entries and the two weapon-effect call sites before enabling a build.
constexpr Build builds[] = {
    {0x39DA50,0x1ACF40,0x1E2FB0,0x22A010,0x204C60,0x155EF0,0x3B7FD0,0x38FBF0,0x398530,0x14A0C0,0x40BC80,0x40A030,0x274F50,0x3441B0}, // BG / BG2 2.6.6
    {0x39DA90,0x1ACFD0,0x1E3040,0x22A0A0,0x204CF0,0x155F80,0x3B8010,0x38FC30,0x398570,0x14A150,0x40C320,0x40A680,0x274FE0,0x3441F0}, // IWD 2.6.6
    {0x39E090,0x1AD150,0x1E31C0,0x22A270,0x204EC0,0x156100,0x3B8610,0x390230,0x398B70,0x14A2D0,0x40CB20,0x40AED0,0x2751C0,0x3447F0}, // BG / BG2 2.7.3
    {0x39E0C0,0x1AD1D0,0x1E3240,0x22A2F0,0x204F40,0x156180,0x3B8640,0x390260,0x398BA0,0x14A350,0x40D050,0x40B3B0,0x275240,0x344820}  // IWD 2.7.3
};
bool calls(Byte* after, Byte* fn) {
    return after[-5] == 0xE8 && after + field<int32_t>(after - 4, 0) == fn;
}
template<class Fn> bool queueHook(Byte* address, Fn replacement, Fn& original) {
    return MH_CreateHook(address, reinterpret_cast<void*>(replacement),
        reinterpret_cast<void**>(&original)) == MH_OK && MH_QueueEnableHook(address) == MH_OK;
}

bool eeexPresent(const std::wstring& gameDirectory) {
    // EEex locates and patches some of the same entry points. Its DLL can still
    // be waiting to load when InitializeASI runs. Leave those bytes intact.
    if (GetModuleHandleW(L"EEex.dll") ||
        GetFileAttributesW((gameDirectory + L"\\EEex.dll").c_str()) != INVALID_FILE_ATTRIBUTES) return true;

    // Match the override marker used by the companion installer as well.
    WIN32_FIND_DATAW entry{};
    HANDLE search = FindFirstFileW((gameDirectory + L"\\override\\M*EEex*.lua").c_str(), &entry);
    if (search == INVALID_HANDLE_VALUE) return false;
    bool found = false;
    do {
        const wchar_t* extension = wcsrchr(entry.cFileName, L'.');
        if (!(entry.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) && extension && _wcsicmp(extension, L".lua") == 0) {
            found = true;
            break;
        }
    } while (FindNextFileW(search, &entry));
    FindClose(search);
    return found;
}

bool installCombatHooks(Byte* base, bool withEEex) {
    useEEexCriticalMarks = withEEex;
    auto dos = reinterpret_cast<IMAGE_DOS_HEADER*>(base);
    auto nt = reinterpret_cast<IMAGE_NT_HEADERS64*>(base + dos->e_lfanew);
    for (auto& b : builds) {
        if (nt->OptionalHeader.SizeOfCode < DWORD(b.swing + 0x1401)) continue;
        auto ranged = base + b.swing + 0x8E8, melee = base + b.swing + 0xD01;
        if (std::memcmp(base + b.apply, "\x40\x55\x53\x41\x54\x41\x56\x48", 8) ||
            std::memcmp(base + b.displayDamage, "\x40\x55\x56\x41\x55\x41\x56\x41", 8)) continue;
        bool hitAvailable = std::memcmp(base + b.hit, "\x48\x89\x5c\x24\x20\x4c\x89\x44", 8) == 0;
        // EEex itself intercepts AddEffect. Resolved damage and misses are
        // independent of these hooks used to follow a critical weapon effect.
        if (!withEEex && (!hitAvailable || !calls(ranged, base + b.projectile) || !calls(melee, base + b.message) ||
            std::memcmp(base + b.copy, "\x48\x89\x5c\x24\x08\x48\x89\x6c", 8) ||
            std::memcmp(base + b.projectile, "\x0f\xb7\x41\x60\x48\x83\xc1\x78", 8) ||
            std::memcmp(base + b.message, "\x48\x89\x5c\x24\x08\x48\x89\x74", 8))) continue;
        if (!queueHook(base + b.apply, onApply, apply) ||
            !queueHook(base + b.displayDamage, onDisplayDamage, displayDamage) ||
            (hitAvailable && !queueHook(base + b.hit, onHit, hit))) return false;
        if (!withEEex) {
            rangedReturn = ranged;
            meleeReturn = melee;
            if (!queueHook(base + b.copy, onCopy, copyEffect) ||
                !queueHook(base + b.projectile, onProjectileAdd, projectileAdd) ||
                !queueHook(base + b.message, onMessageAdd, messageAdd)) return false;
        }
        auto damage = base + b.weaponDamage;
        auto notify = base + b.feedback;
        auto backstab = damage + 0xD64;
        auto sneakAttack = damage + 0x97E; // 3E sneak attack damage, after the bonus dice are applied
        auto rangedBlock = base + b.swing + 0x819;
        auto meleeBlock = base + b.swing + 0x13FC;
        if (calls(backstab + 5, notify) && calls(rangedBlock + 5, notify) && calls(meleeBlock + 5, notify) &&
            !std::memcmp(damage, "\x40\x55\x53\x56\x57\x41\x54", 7)) {
            feedback = reinterpret_cast<Feedback>(notify);
            backstabResume = backstab + 5;
            rangedResume = rangedBlock + 5;
            meleeResume = meleeBlock + 5;
            auto observe = [](Byte* site, void (*adapter)()) {
                return MH_CreateHook(site, reinterpret_cast<void*>(adapter), nullptr) == MH_OK &&
                    MH_QueueEnableHook(site) == MH_OK;
            };
            if (calls(sneakAttack + 5, notify) && !std::memcmp(sneakAttack - 3, "\x8D\x50\x52", 3)) {
                sneakAttackResume = sneakAttack + 5;
                if (!observe(sneakAttack, sneakAttackFeedbackSite)) return false;
            }
            if (!queueHook(damage, onWeaponDamage, weaponDamage) ||
                !observe(backstab, backstabFeedbackSite) || !observe(rangedBlock, rangedIneffectiveSite) ||
                !observe(meleeBlock, meleeIneffectiveSite)) return false;
        }
        // TimeSynchBroadcast loads g_pChitin and then calls SendSpecificMessage.
        // Leave local combat working when another mod has replaced a multiplayer entry.
        auto sync = base + b.timeSync;
        if (!std::memcmp(sync + 0xF, "\x48\x8B\x05", 3) && calls(sync + 0xA9, base + b.send) &&
            !std::memcmp(base + b.find, "\x41\x8B\xC0\x41\xBA", 5) &&
            !std::memcmp(base + b.fetch, "\x48\x89\x5C\x24\x18\x56\x57", 7) &&
            !std::memcmp(base + b.update, "\x48\x89\x5C\x24\x20\x55\x56", 7)) {
            chitin = reinterpret_cast<Byte**>(sync + 0x16 + field<int32_t>(sync, 0x12));
            sendSpecific = reinterpret_cast<SendSpecific>(base + b.send);
            findRemote = reinterpret_cast<FindRemote>(base + b.find);
            if (!queueHook(base + b.fetch, onFetch, fetchMessage) ||
                !queueHook(base + b.update, onUpdateSprite, updateSprite)) return false;
        }
        return MH_ApplyQueued() == MH_OK;
    }
    return false;
}
}

// R15 holds the victim at these sites. The normal fourth argument is
// zero there; the adapter passes the victim in its place and we restore zero.
extern "C" void combatFeedback(void* attacker, unsigned id, int int1, void* victim,
        int int3, unsigned ref1, int int4, void* stringIn) {
    if ((id == 1 || id == 0x52) && activeRoll && activeRoll->attacker == attacker && activeRoll->target == victim)
        activeRoll->backstab = true;
    if (id == 0x25) publish(victim, WeaponIneffective, 0, attacker);
    feedback(attacker, id, int1, 0, int3, ref1, int4, stringIn);
}

void startCombatEvents(const std::wstring& gameDirectory) {
    auto base = reinterpret_cast<Byte*>(GetModuleHandleW(nullptr));
    if (!installCombatHooks(base, eeexPresent(gameDirectory))) return;
    wchar_t name[96];
    swprintf_s(name, L"Local\\BG2Radar.Combat.1.%lu", GetCurrentProcessId());
    HANDLE mapping = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, sizeof(Stream), name);
    if (mapping) {
        auto stream = static_cast<Stream*>(MapViewOfFile(mapping, FILE_MAP_WRITE, 0, 0, sizeof(Stream)));
        currentStream.store(stream);
        // Keep the name available to companions which attach or restart later.
        if (!stream) CloseHandle(mapping);
    }
}
