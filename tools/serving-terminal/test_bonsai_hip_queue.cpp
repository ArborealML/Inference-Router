#define main peer_adapter_controls
#include "test_air_native_terminal.cpp"
#undef main

#include "server-queue.h"

namespace {
enum class cut { ready, deferred, popped_while_yielding };

void test_cancel(cut scenario) {
    original wire(4);
    server_queue queue;
    server_response results;
    server_response_reader reader(queue, results, 1);
    const int original_id = reader.get_new_id();
    std::promise<void> pre_slot, permit_worker_return, permit_yield_end, yield_started;
    auto worker_return = permit_worker_return.get_future();
    auto yield_end = permit_yield_end.get_future();
    bool sent = false;
    bool repost_observed = false;

    queue.on_new_task([&](server_task && task, bool yielding) {
        if (task.type == SERVER_TASK_TYPE_CANCEL) {
            assert(task.id_target == original_id && task.id != original_id);
            if (yielding) return false;
            if (scenario == cut::popped_while_yielding) assert(repost_observed);
            queue.terminate();
            return true;
        }
        if (task.type != SERVER_TASK_TYPE_COMPLETION) return true;
        assert(task.id == original_id && task.native_use == wire.use);
        if (scenario == cut::deferred) {
            queue.defer(std::move(task));
            pre_slot.set_value();
            return true;
        }
        if (scenario == cut::popped_while_yielding && yielding) {
            pre_slot.set_value();
            assert(worker_return.wait_for(std::chrono::seconds(2)) == std::future_status::ready);
            return false;
        }
        assert(scenario == cut::popped_while_yielding);
        repost_observed = true;
        sent = task.native_use->start(task.id, {});
        return true;
    });
    queue.on_update_slots([&] {
        if (scenario == cut::popped_while_yielding) {
            queue.yield_to_queue([&] {
                yield_started.set_value();
                assert(yield_end.wait_for(std::chrono::seconds(2)) == std::future_status::ready);
            });
        }
    });
    const auto post = [&] {
        server_task task(SERVER_TASK_TYPE_COMPLETION);
        task.id = original_id;
        reader.post_tasks({std::move(task)}, false, wire.use);
    };
    if (scenario == cut::ready) {
        post();
        reader.complete_native_use();
        wire.use->seal();
    }
    if (scenario == cut::popped_while_yielding) {
        server_task wake(SERVER_TASK_TYPE_METRICS);
        wake.id = queue.get_new_id();
        queue.post(std::move(wake));
    }
    auto owner = std::async(std::launch::async, [&] { queue.start_loop(); });
    if (scenario == cut::popped_while_yielding) {
        assert(yield_started.get_future().wait_for(std::chrono::seconds(2)) == std::future_status::ready);
    }
    if (scenario != cut::ready) {
        post();
        assert(pre_slot.get_future().wait_for(std::chrono::seconds(2)) == std::future_status::ready);
        if (scenario == cut::deferred) assert(queue.queue_tasks_deferred_size() == 1);
        reader.complete_native_use();
        wire.use->seal();
        if (scenario == cut::deferred) assert(queue.queue_tasks_deferred_size() == 0);
        if (scenario == cut::popped_while_yielding) {
            permit_worker_return.set_value();
            permit_yield_end.set_value();
        }
    }
    assert(owner.wait_for(std::chrono::seconds(3)) == std::future_status::ready);
    owner.get();
    assert(!sent);
    wire.expect_closed();
}
}

int main() {
    test_cancel(cut::ready);
    test_cancel(cut::deferred);
    test_cancel(cut::popped_while_yielding);
    std::puts("3 Bonsai original-ID queue cuts passed");
}
