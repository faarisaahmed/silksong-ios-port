// iOS port: how much memory the game uses and how much iOS lets it have (IOSPort.Mods.MemoryWatch).
#include <mach/mach.h>
#include <os/proc.h>

// The figure iOS closes apps by (Xcode's memory gauge), in bytes.
extern "C" long long IOSPortMemoryUsed()
{
    task_vm_info_data_t info;
    mach_msg_type_number_t count = TASK_VM_INFO_COUNT;
    if (task_info(mach_task_self(), TASK_VM_INFO, (task_info_t)&info, &count) != KERN_SUCCESS)
        return -1;
    return (long long)info.phys_footprint;
}

// How much more the game can use before iOS closes it, in bytes.
extern "C" long long IOSPortMemoryLeft()
{
    return (long long)os_proc_available_memory();
}
