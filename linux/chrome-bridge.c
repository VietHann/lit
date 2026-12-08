#define _GNU_SOURCE
#include <unistd.h>
#include <sys/wait.h>
#include <sys/prctl.h>
#include <signal.h>
#include <errno.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <ctype.h>

static char *convert_path(const char *path) {
    if (!isalpha((unsigned char)path[0]) || path[1] != ':' || (path[2] != '\\' && path[2] != '/')) return NULL;
    const char *prefix = getenv("WINEPREFIX");
    if (!prefix || prefix[0] != '/') return NULL;
    size_t len = strlen(prefix) + strlen(path) + 32;
    char *result = malloc(len);
    if (!result) return NULL;
    snprintf(result, len, "%s/dosdevices/%c:%s", prefix, (char)tolower((unsigned char)path[0]), path + 2);
    for (char *p = result + strlen(prefix) + 12; *p; p++) if (*p == '\\') *p = '/';
    return result;
}
static char *translate(const char *arg) {
    const char *value = NULL;
    if (!strncmp(arg,"--user-data-dir=",16)) value=arg+16;
    else if (!strncmp(arg,"--load-extension=",17)) value=arg+17;
    else return strdup(arg);
    size_t cap = strlen(arg) + 4096;
    char *result = calloc(1, cap);
    if (!result) return NULL;
    strncat(result,arg,value-arg);
    char *copy=strdup(value), *save=NULL;
    if (!copy) {free(result);return NULL;}
    for (char *part=strtok_r(copy,",",&save);part;part=strtok_r(NULL,",",&save)) {
        char *unixpath=convert_path(part);
        if (!unixpath || strlen(result)+strlen(unixpath)+2>=cap) { free(unixpath);free(copy);free(result);return NULL; }
        if (result[strlen(result)-1]!='=') strcat(result,",");
        strcat(result,unixpath);free(unixpath);
    }
    free(copy);return result;
}
int main(int argc, char **argv) {
    char **args=calloc((size_t)argc+1,sizeof(*args)); if (!args) return 1;
    args[0]="/opt/google/chrome/chrome";
    for (int i=1;i<argc;i++) if (!(args[i]=translate(argv[i]))) {fprintf(stderr,"Unsupported path argument\n");return 2;}
    pid_t parent=getpid(), child=fork();
    if (child==0) {prctl(PR_SET_PDEATHSIG,SIGTERM); if(getppid()!=parent) _exit(1); execv(args[0],args);_exit(127);}
    if (child<0) return 1;
    int status; while(waitpid(child,&status,0)<0) if(errno!=EINTR)return 1;
    return WIFEXITED(status)?WEXITSTATUS(status):1;
}
