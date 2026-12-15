#include "hooks.h"
#include "state.h"
#include "worker_defer.h"

namespace fiberish {

bool HookManager::on_interrupt(EmuState* state, uint8_t vector) {
    if (WorkerDeferInterrupt(state, vector)) return true;
    if (handlers_[vector]) {
        return handlers_[vector](state, vector);
    }
    return false;  // No hook -> Unhandled Interrupt -> Fault
}

}  // namespace fiberish
