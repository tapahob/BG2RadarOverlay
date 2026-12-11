#include <windows.h>
#include <MinHook.h>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <cwchar>
#include <intrin.h>

namespace {
// Top-level uiItems have stable addresses in the live menu. A list also renders
// temporary copies of its rows; the list's own bounds already cover those.
struct Bounds { int x, y, w, h; };
struct Item { const void* widget; Bounds bounds; };
constexpr int capacity = 2048;
struct Frame { LONG sequence; int count; Item items[capacity]; };
static_assert(sizeof(Item) == 24 && offsetof(Frame, items) == 8);
Frame* shared;
thread_local int count;
thread_local Item items[capacity];
const BYTE* menuReturn;

using DrawItem = bool (*)(const void*, const void*, const Bounds*, int, const void*);
DrawItem original;

bool observeItem(const void* item, const void* origin, const Bounds* clip, int opacity, const void* context) {
    // The menu renderer supplies the final logical screen bounds, including its
    // alignment and offset. A false result means the engine skipped this instance.
    bool topLevel = _ReturnAddress() == menuReturn && item && clip && opacity > 0;
    Bounds bounds = topLevel ? *clip : Bounds{};
    bool drawn = original(item, origin, clip, opacity, context);
    if (drawn && topLevel && bounds.w > 0 && bounds.h > 0 && count <= capacity) {
        if (count < capacity) items[count] = {item, bounds};
        ++count;
    }
    return drawn;
}

void* findMenuDraw() {
    const auto base = reinterpret_cast<const BYTE*>(GetModuleHandleW(nullptr));
    auto nt = reinterpret_cast<const IMAGE_NT_HEADERS*>(base + reinterpret_cast<const IMAGE_DOS_HEADER*>(base)->e_lfanew);
    constexpr BYTE before[] = {0x48,0xC1,0xE8,0x20,0x03,0x45,0xD4,0x89,0x45,0xC4,0x8B,0x45,0xD0,0x01,0x45,0xC0,0xE8};
    constexpr BYTE after[] = {0x84,0xC0,0x0F,0x84};
    constexpr BYTE entry[] = {0x40,0x55,0x53,0x57,0x41,0x55,0x41,0x57,0x48};
    const BYTE* target = nullptr;
    for (auto section = IMAGE_FIRST_SECTION(nt); section < IMAGE_FIRST_SECTION(nt) + nt->FileHeader.NumberOfSections; ++section) {
        if (std::memcmp(section->Name, ".text", 6)) continue;
        auto code = base + section->VirtualAddress;
        auto size = section->Misc.VirtualSize;
        for (size_t i = 0; i + sizeof(before) + 4 + sizeof(after) <= size; ++i) {
            if (code[i] != before[0] || std::memcmp(code+i, before, sizeof(before))) continue;
            const size_t next = i + sizeof(before) + 4;
            if (std::memcmp(code+next, after, sizeof(after))) continue;
            int32_t displacement;
            std::memcpy(&displacement, code+next-4, sizeof(displacement));
            auto offset = static_cast<int64_t>(next) + displacement;
            if (offset < 0 || offset + sizeof(entry) > size || std::memcmp(code+offset, entry, sizeof(entry))) continue;
            if (target) return nullptr;
            target = code+offset;
            menuReturn = code+next;
        }
    }
    return const_cast<BYTE*>(target);
}
}

void startHudVisibility() {
    auto target = findMenuDraw();
    if (!target) return;
    wchar_t name[96];
    swprintf_s(name, L"Local\\BG2Radar.Hud.1.%lu", GetCurrentProcessId());
    HANDLE mapping = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, sizeof(Frame), name);
    if (!mapping) return;
    shared = static_cast<Frame*>(MapViewOfFile(mapping, FILE_MAP_WRITE, 0, 0, sizeof(Frame)));
    if (shared && MH_CreateHook(target, reinterpret_cast<void*>(&observeItem), reinterpret_cast<void**>(&original)) == MH_OK &&
        MH_EnableHook(target) == MH_OK) return;
    if (shared) UnmapViewOfFile(shared);
    CloseHandle(mapping);
    shared = nullptr;
}

void publishHudVisibility() {
    if (!shared) return;
    InterlockedIncrement(&shared->sequence);
    shared->count = count;
    if (count <= capacity) std::memcpy(shared->items, items, sizeof(Item) * count);
    InterlockedIncrement(&shared->sequence);
    count = 0;
}
