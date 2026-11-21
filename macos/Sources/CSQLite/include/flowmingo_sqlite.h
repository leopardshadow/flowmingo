#ifndef FLOWMINGO_SQLITE_H
#define FLOWMINGO_SQLITE_H

#include <sqlite3.h>

static inline sqlite3_destructor_type flowmingo_sqlite_transient(void) {
    return SQLITE_TRANSIENT;
}

#endif
