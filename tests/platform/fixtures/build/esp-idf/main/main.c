#include <stdio.h>
#include "freertos/FreeRTOS.h"
#include "freertos/task.h"
#include "esp_chip_info.h"
#include "esp_flash.h"
#include "esp_system.h"

void app_main(void)
{
    esp_chip_info_t chip_info;
    esp_chip_info(&chip_info);
    uint32_t flash_size = 0;
    esp_flash_get_size(NULL, &flash_size);
    printf("EMBIT_SMOKE boot model=%d cores=%d revision=%d flash_bytes=%lu\n",
        (int)chip_info.model, (int)chip_info.cores, (int)chip_info.revision,
        (unsigned long)flash_size);
    for (int i = 0; i < 3; ++i) {
        vTaskDelay(pdMS_TO_TICKS(1000));
        printf("EMBIT_SMOKE tick %d\n", i);
    }
    printf("EMBIT_SMOKE done\n");
}
