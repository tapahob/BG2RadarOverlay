// Drive the real callbacks and inspect their outgoing events without a running game.
// Including the implementation keeps the observers private to the ASI in production.
#include "../CombatEvents.cpp"
#include <filesystem>
#include <fstream>
#include <stdexcept>

namespace {
template<class T> void setField(void* object, size_t offset, T value) {
    std::memcpy(static_cast<Byte*>(object) + offset, &value, sizeof(value));
}

struct Actor {
    Byte sprite[0x600]{}, area[0x700]{}, game[0x6630]{};
    Actor() {
        setField(sprite, 0x18, &area[0]);
        setField(area, 0x228, &game[0]);
        setField(game, 0x6598, &area[0]);
        setField(area, 0x5C8 + 0x80, 800);
        setField(area, 0x5C8 + 0x84, 600);
        setField(sprite, 0xC, 400);
        setField(sprite, 0x10, 300);
    }
};

Stream events{};
int originalCalls, originalResisted;
void originalDisplay(void*, void*, int resisted) {
    ++originalCalls;
    originalResisted = resisted;
}
void require(bool ok, const char* scenario) {
    if (!ok) throw std::runtime_error(scenario);
}

void checkCastRefresh() {
    CastAnnouncements casts;
    require(!casts.due(1, 0, 0), "idle sprites send nothing");
    require(casts.due(1, 10, 0) && casts.due(129, 20, 1), "independent casters start immediately");
    require(!casts.due(1, 10, 249) && casts.due(1, 10, 250),
        "a dropped start is repaired at the next refresh");
    require(casts.due(1, 0, 251) && !casts.due(1, 0, 500) && casts.due(1, 0, 501) &&
        casts.due(1, 0, 751) && !casts.due(1, 0, 1001),
        "a dropped stop has two spaced retries, then idle traffic ceases");
    require(casts.due(129, 0, 1002) && casts.due(129, 30, 1003) && !casts.due(129, 30, 1252) &&
        casts.due(129, 30, 1253), "a new cast supersedes the pending clear");
}

// Two clients with different cameras and object IDs, connected at the same
// SendSpecificMessage / FetchMessage boundary used by the game.
void checkPeerEvents() {
    Actor sender, receiver;
    Byte fakeChitin[0x1098]{};
    auto singleton = &fakeChitin[0];
    chitin = &singleton;
    auto net = fakeChitin + 0x218;
    setField(net, 0xB1, Byte(1));
    setField(fakeChitin, 0x1090, &receiver.game[0]);
    setField(net, 0x15C, 41);
    setField(sender.sprite, 0x50, 41);
    setField(sender.sprite, 0x54, 321);
    setField(sender.area, 0x5C8 + 0xC0, 1000); // target off the sender's screen
    setField(receiver.area, 0x5C8 + 0xC0, 200);
    std::memcpy(sender.area + 0x204, "AR0602", 6);
    std::memcpy(receiver.area + 0x204, "AR0602", 6);

    static std::array<Byte, 3 + sizeof(PeerEvent)> packet;
    static unsigned sends;
    sendSpecific = [](void*, const void*, unsigned flags, Byte type, Byte subtype, const void* data, unsigned size) -> Byte {
        require(flags == 0x100 && size == sizeof(PeerEvent), "broadcast exactly one event to other players");
        packet[0] = 0xff;
        packet[1] = type;
        packet[2] = subtype;
        std::memcpy(packet.data() + 3, data, size);
        ++sends;
        return 1;
    };
    static bool mappingReady = true;
    findRemote = [](void*, int player, int object, int* actor) {
        if (!mappingReady || player != 41 || object != 321) return 0;
        *actor = 73;
        return 1;
    };
    fetchMessage = [](void*, int*, int*, unsigned* size) {
        *size = unsigned(packet.size());
        return packet.data();
    };
    auto deliver = [&] {
        unsigned size;
        int from = 0, to = 1;
        require(onFetch(net, &from, &to, &size) == packet.data(), "return original game message");
        return events.slots[(events.cursor - 1) % 128].event;
    };
    auto before = events.cursor;
    for (auto kind : {Miss, Critical, Fire, Normal, BackstabCritical, WeaponIneffective}) {
        int amount = kind == Miss || kind == WeaponIneffective ? 0 : 19;
        auto count = sends;
        publish(sender.sprite, kind, amount);
        auto impact = deliver();
        require(sends == count + 1 && events.cursor == ++before && impact.actor == 73 &&
            impact.kind == kind && impact.damage == amount && impact.x == 0.25f,
            "off-screen attack delivered once in receiver coordinates without rebroadcast");
    }
    mappingReady = false;
    auto unbound = deliver();
    require(events.cursor == ++before && unbound.actor == -1 && unbound.kind == WeaponIneffective &&
        unbound.x == 0.25f, "draw a positioned impact while object mapping catches up");
    receiver.area[0x204] = 'X';
    deliver();
    receiver.area[0x204] = 'A';
    receivePeer(packet.data(), 3, receiver.game);
    packet[1] = 0;
    deliver();
    require(events.cursor == before, "ignore another area, truncated payload and unrelated traffic");

    Byte caster[0x4AE8]{}, spell[16]{};
    std::memcpy(caster, sender.sprite, sizeof(sender.sprite));
    std::memcpy(spell + 8, "SPPR103", 7);
    setField(caster, 0x4998, 1);
    setField(caster, 0x4AE0, &spell[0]);
    updateSprite = [](void*) {};
    auto count = sends;
    setField(caster, 0x50, 42);
    onUpdateSprite(caster);
    require(sends == count, "a replica does not announce a cast");
    setField(caster, 0x50, 41);
    onUpdateSprite(caster);
    deliver();
    require(events.cursor == before, "an unmapped spell never labels another actor");
    mappingReady = true;
    auto casting = deliver();
    require(sends == count + 1 && casting.kind == CastState && casting.actor == 73 &&
        !std::memcmp(&casting.x, "SPPR103", 8), "deliver Cure Light Wounds to the remote caster label");
    setField(caster, 0x4998, 0);
    onUpdateSprite(caster);
    auto ended = deliver();
    require(sends == count + 2 && ended.kind == CastState && field<uint64_t>(&ended, offsetof(Event, x)) == 0,
        "an interrupted or finished cast clears the remote label");
    setField(net, 0xB1, Byte(0));
    publish(sender.sprite, Miss, 0);
    require(sends == count + 2, "single-player combat sends no network traffic");
    chitin = nullptr;
}

// Optional integration check against a supported game executable mapped as an
// image in this test process. No game code is executed and the file is read-only.
void checkGameImage(const wchar_t* path) {
    HMODULE image = LoadLibraryExW(path, nullptr, DONT_RESOLVE_DLL_REFERENCES);
    require(image != nullptr, "map game image");
    auto base = reinterpret_cast<Byte*>(image);
    require(MH_Initialize() == MH_OK, "initialize hooks");
    require(installCombatHooks(base, true), "install EEex-compatible damage hooks");
    require(weaponDamage && feedback && sneakAttackResume && apply && displayDamage && hit && !copyEffect && !projectileAdd && !messageAdd,
        "compatible mode observes individual effects without installing critical tracking");
    require(MH_Uninitialize() == MH_OK, "restore game image");
    require(MH_Initialize() == MH_OK, "initialize vanilla hooks");
    require(installCombatHooks(base, false) && copyEffect && projectileAdd && messageAdd,
        "full tracking remains available after restoring the clean image");
    require(MH_Uninitialize() == MH_OK, "restore vanilla hooks");
    require(chitin && sendSpecific && fetchMessage && findRemote && updateSprite, "multiplayer hooks match game image");
    chitin = nullptr;
    FreeLibrary(image);
}
}

int wmain(int argc, wchar_t** argv) {
    if (argc == 2) checkGameImage(argv[1]);
    namespace fs = std::filesystem;
    auto game = fs::temp_directory_path() / (L"BG2Radar-EEex-test-" + std::to_wstring(GetCurrentProcessId()));
    require(fs::create_directory(game), "create isolated game directory");
    require(!eeexPresent(game.wstring()), "native combat is available in a clean installation");
    std::ofstream(game / "EEex.dll").put(' ');
    require(eeexPresent(game.wstring()), "detect installed EEex before its DLL loads");
    fs::remove(game / "EEex.dll");
    fs::create_directory(game / "override");
    auto radarScript = game / "override" / "M_RDRCRT.lua";
    std::ofstream(radarScript).put(' ');
    require(!eeexPresent(game.wstring()), "Radar's own script does not indicate EEex");
    auto eeexScript = game / "override" / "M___EEex.lua";
    std::ofstream(eeexScript).put(' ');
    require(eeexPresent(game.wstring()), "detect EEex by its override script alone");
    fs::remove(eeexScript);
    fs::remove(radarScript);
    fs::remove(game / "override");
    fs::remove(game);

    Actor actor;
    Byte effect[0x158]{};
    currentStream.store(&events);
    displayDamage = originalDisplay;
    // Roll 11, resist 3. The game logs 8, then clamps the victim's 4 HP to zero.
    apply = [](void* e, void* target) {
        setField(e, 0x1C, 8);
        onDisplayDamage(e, target, 3);
        setField(target, 0x57C, int16_t(0));
        return 1;
    };
    setField(actor.sprite, 0x57C, int16_t(4));
    setField(effect, 0x1C, 11);
    record(effect, true);
    require(onApply(effect, actor.sprite) == 1 && originalCalls == 1 && originalResisted == 3,
        "forward original feedback and effect result");
    require(events.cursor == 1 && events.slots[0].event.damage == 8 && events.slots[0].event.kind == Critical,
        "lethal critical uses logged damage once");

    // The HP change differs by one. Keep the exact amount even for a tiny elemental hit.
    apply = [](void* e, void* target) {
        setField(e, 0x1C, 2);
        onDisplayDamage(e, target, 0);
        setField(target, 0x57C, int16_t(8));
        return 1;
    };
    setField(actor.sprite, 0x57C, int16_t(9));
    setField(effect, 0x20, 0x40000);
    onApply(effect, actor.sprite);
    require(events.cursor == 2 && events.slots[1].event.damage == 2 && events.slots[1].event.kind == Lightning,
        "one-point discrepancy uses logged elemental damage");

    // An unlogged outer effect causes a logged inner hit on the same actor.
    apply = [](void* e, void* target) {
        if (field<int>(e, 0x1C) == 5) {
            Byte nested[0x158]{};
            setField(nested, 0x1C, 8);
            onApply(nested, target);
            setField(target, 0x57C, int16_t(0));
        } else {
            onDisplayDamage(e, target, 0);
            setField(target, 0x57C, int16_t(5));
        }
        return 1;
    };
    setField(actor.sprite, 0x57C, int16_t(12));
    setField(effect, 0x1C, 5);
    onApply(effect, actor.sprite);
    require(events.cursor == 4 && events.slots[2].event.damage == 8 && events.slots[3].event.damage == 5,
        "silent effect excludes nested HP loss independently of logged amount");

    apply = [](void* e, void* target) {
        setField(e, 0x1C, 0);
        onDisplayDamage(e, target, 6);
        return 1;
    };
    onApply(effect, actor.sprite);
    require(events.cursor == 4 && originalCalls == 4 && originalResisted == 6,
        "fully resisted hit forwards feedback without a damage number");

    // Two components of the same strike arrive before any HP scan. The
    // compatible path has no weapon marks and must retain both amounts/types.
    setField(effect, 0x20, 0x80000);
    setField(effect, 0x1C, 7);
    onDisplayDamage(effect, actor.sprite, 3);
    setField(effect, 0x20, 0x20000);
    setField(effect, 0x1C, 2);
    onDisplayDamage(effect, actor.sprite, 0);
    require(events.cursor == 6 && events.slots[4].event.kind == Fire && events.slots[4].event.damage == 7 &&
        events.slots[5].event.kind == Cold && events.slots[5].event.damage == 2,
        "separate resolved fire and cold components");

    useEEexCriticalMarks = true;
    Byte arrowDamage[sizeof(effect)]{};
    setField(arrowDamage, 0x6C, 0x52435254);
    apply = [](void* e, void* target) {
        onDisplayDamage(e, target, 2);
        return 1;
    };
    setField(arrowDamage, 0x1C, 9);
    onApply(effect, actor.sprite); // An unrelated cold rider lands first.
    onApply(arrowDamage, actor.sprite);
    require(events.cursor == 8 && events.slots[6].event.kind == Cold &&
        events.slots[7].event.kind == Critical && events.slots[7].event.damage == 9,
        "EEex critical mark belongs to the weapon effect and uses resolved damage");

    feedback = [](void*, unsigned, int, int int2, int, unsigned, int, void*) {
        require(int2 == 0, "forward the original feedback parameters");
    };
    weaponDamage = [](void* attacker, void* e, void*, int attack, int, void*, short, short, void* victim, int) {
        if (attack) combatFeedback(attacker, attack, 0, victim, 0, -1, 0, nullptr);
        return e;
    };
    setField(actor.sprite, 0x48, 101);
    for (bool eeex : {false, true}) {
        useEEexCriticalMarks = eeex;
        for (int crit : {0, 1}) {
            for (int successId : {1, 0x52}) {
                Byte weaponEffect[sizeof(effect)]{};
                setField(weaponEffect, 0x10, 12);
                setField(weaponEffect, 0x1C, 35);
                void* result = onWeaponDamage(&actor, weaponEffect, nullptr, successId, crit, nullptr, 0, 0, actor.sprite, 0);
                require(result == weaponEffect && activeRoll == nullptr, "return original weapon effect and close roll");
                Byte delivered[sizeof(effect)];
                std::memcpy(delivered, weaponEffect, sizeof(delivered));
                onApply(delivered, actor.sprite);
                auto event = events.slots[(events.cursor - 1) % 128].event;
                require(event.kind == (crit ? BackstabCritical : Backstab) && event.damage == 35 && event.actor == 101,
                    "copied backstab keeps its own critical state and resolved damage");
                setField(weaponEffect, 0x6C, 77);
                onWeaponDamage(&actor, weaponEffect, nullptr, successId, crit, nullptr, 0, 0, actor.sprite, 0);
                require(field<int>(weaponEffect, 0x6C) == 77, "respect another mod's extended parameter");
                setField(weaponEffect, 0x6C, 0);
                onWeaponDamage(&actor, weaponEffect, nullptr, 0x53, crit, nullptr, 0, 0, actor.sprite, 0);
                require(field<int>(weaponEffect, 0x6C) == 0, "a rejected sneak attack does not inherit a successful roll");
            }
        }
    }
    auto beforeBlock = events.cursor;
    Byte attacker[0x40]{};
    setField(attacker, 0x38, Byte(255));
    combatFeedback(attacker, 0x25, 0, actor.sprite, 0, -1, 0, nullptr);
    auto block = events.slots[beforeBlock % 128].event;
    require(events.cursor == beforeBlock + 1 && block.kind == WeaponIneffective && block.damage == 0 &&
        block.actor == 101, "weapon immunity publishes one numberless event at the victim");
    setField(actor.game, 0x6618 + 5 * sizeof(int), 101);
    setField(attacker, 0x38, Byte(200));
    int forwarded = 0;
    feedback = [](void*, unsigned id, int, int, int, unsigned, int, void* counter) {
        require(id == 0x25, "forward weapon immunity feedback");
        ++*static_cast<int*>(counter);
    };
    combatFeedback(attacker, 0x25, 0, actor.sprite, 0, -1, 0, &forwarded);
    require(events.cursor == beforeBlock + 1 && forwarded == 1,
        "hostile ineffective attack on a party member only forwards game feedback");
    setField(attacker, 0x38, Byte(2));
    combatFeedback(attacker, 0x25, 0, actor.sprite, 0, -1, 0, &forwarded);
    require(events.cursor == beforeBlock + 2, "friendly ineffective attack still shows on a party member");
    checkCastRefresh();
    checkPeerEvents();
}
