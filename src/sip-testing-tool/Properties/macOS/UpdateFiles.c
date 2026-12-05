#include <stdio.h>
#include <string.h>
#include <sys/file.h>
#include <sys/stat.h>
#include <unistd.h>

int main(int argc, char *argv[])
{
    if (argc == 2 && strcmp(argv[1], "lock") == 0) {
        struct stat info;
        if (fstat(STDIN_FILENO, &info) != 0) {
            perror("fstat");
            return 1;
        }
        if (!S_ISREG(info.st_mode)) {
            fputs("The update lock is not a regular file.\n", stderr);
            return 1;
        }
        if (flock(STDIN_FILENO, LOCK_EX | LOCK_NB) == 0) {
            return 0;
        }
        perror("flock");
        return 1;
    }
    if (argc == 4 && strcmp(argv[1], "swap") == 0) {
        if (renamex_np(argv[2], argv[3], RENAME_SWAP) == 0) {
            return 0;
        }
        perror("renamex_np(RENAME_SWAP)");
        return 1;
    }
    fputs("Usage: sip-update-files lock < lockfile | sip-update-files swap path1 path2\n", stderr);
    return 1;
}
